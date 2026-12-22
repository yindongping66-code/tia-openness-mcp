using System;
using System.IO;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TiaMcp.Worker
{
    /// <summary>
    /// Real V20 Openness Worker: independent process (net48 / x64) speaking
    /// line-delimited JSON-RPC 2.0 over stdin/stdout with the MCP Server.
    /// Stdout carries protocol lines only; all logging goes to stderr, and
    /// Console.Out is redirected to stderr so library code cannot pollute
    /// the protocol stream.
    /// </summary>
    internal static class Program
    {
        private static readonly object WriteLock = new object();

        private static int Main(string[] args)
        {
            // Register assembly resolution before any Siemens type is JITted.
            // Only the configured V20 PublicAPI dir (and Portal V20 bin) are
            // probed; V21 assemblies are never loaded by this host.
            var apiDir = VersionProbe.ConfiguredApiDir();
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) => ResolveFromApi(e, apiDir);

            var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            stdout.AutoFlush = true;
            try { Console.SetOut(Console.Error); } catch { }

            long maxRequestBytes = ComputeMaxRequestBytes();
            Log("worker started, pid=" + System.Diagnostics.Process.GetCurrentProcess().Id +
                ", apiDir=" + apiDir + ", maxRequestBytes=" + maxRequestBytes);

            WorkerHost host;
            try
            {
                host = new WorkerHost();
            }
            catch (Exception ex)
            {
                Log("worker host construction failed: " + ex);
                return 1;
            }

            bool shutdown = false;
            while (!shutdown)
            {
                string line;
                bool tooLarge;
                try
                {
                    line = ReadLineLimited(stdin, maxRequestBytes, out tooLarge);
                }
                catch (Exception ex)
                {
                    Log("stdin read failed: " + ex.Message);
                    break;
                }
                if (line == null && !tooLarge) break; // EOF
                if (tooLarge)
                {
                    WriteError(stdout, null, -32600,
                        new WorkerException("VALIDATION_ERROR",
                            "request exceeds the " + maxRequestBytes + " byte limit", false, false,
                            new JObject { ["maxRequestBytes"] = maxRequestBytes }));
                    continue;
                }
                if (line.Trim().Length == 0) continue;

                JToken parsed;
                try
                {
                    parsed = JToken.Parse(line);
                }
                catch (Exception ex)
                {
                    WriteError(stdout, null, -32700,
                        new WorkerException("VALIDATION_ERROR", "parse error: " + ex.Message));
                    continue;
                }

                var req = parsed as JObject;
                if (req == null)
                {
                    WriteError(stdout, null, -32600,
                        new WorkerException("VALIDATION_ERROR",
                            "invalid request: expected a single JSON-RPC object (batch requests are not supported)"));
                    continue;
                }

                JToken id = req["id"];
                bool hasId = id != null;
                if (hasId && id.Type != JTokenType.String && id.Type != JTokenType.Integer &&
                    id.Type != JTokenType.Float && id.Type != JTokenType.Null)
                {
                    WriteError(stdout, null, -32600,
                        new WorkerException("VALIDATION_ERROR", "invalid request: id must be a string, number or null"));
                    continue;
                }
                var jsonrpc = req["jsonrpc"];
                if (jsonrpc == null || jsonrpc.Type != JTokenType.String || (string)jsonrpc != "2.0")
                {
                    WriteError(stdout, hasId ? id : null, -32600,
                        new WorkerException("VALIDATION_ERROR", "invalid request: jsonrpc must be \"2.0\""));
                    continue;
                }
                var methodToken = req["method"];
                if (methodToken == null || methodToken.Type != JTokenType.String ||
                    string.IsNullOrWhiteSpace((string)methodToken))
                {
                    WriteError(stdout, hasId ? id : null, -32600,
                        new WorkerException("VALIDATION_ERROR", "invalid request: method must be a non-empty string"));
                    continue;
                }
                string method = (string)methodToken;

                JObject parameters;
                var paramsToken = req["params"];
                if (paramsToken == null || paramsToken.Type == JTokenType.Null)
                {
                    parameters = new JObject();
                }
                else if (paramsToken is JObject)
                {
                    parameters = (JObject)paramsToken;
                }
                else
                {
                    WriteError(stdout, hasId ? id : null, -32602,
                        new WorkerException("VALIDATION_ERROR", "invalid params: params must be an object"));
                    continue;
                }

                if (!hasId && method != "shutdown")
                {
                    // Notifications cannot report errors or idempotency, so
                    // executing one (especially a write) would be unauditable.
                    WriteError(stdout, null, -32600,
                        new WorkerException("VALIDATION_ERROR",
                            "invalid request: id is required (notifications are not executed)"));
                    continue;
                }

                if (method == "shutdown")
                {
                    if (hasId)
                    {
                        WriteResponse(stdout, id, new JObject
                        {
                            ["ok"] = true,
                            ["mode"] = "real",
                            ["mock"] = false
                        });
                    }
                    shutdown = true;
                    break;
                }

                try
                {
                    JObject result = host.Handle(method, parameters);
                    WriteResponse(stdout, id, result);
                }
                catch (WorkerException wex)
                {
                    Log("ERROR " + method + " [" + wex.Code + "]: " + wex.Message);
                    WriteError(stdout, id, NumericCodeFor(wex.Code), wex);
                }
                catch (Exception ex)
                {
                    Log("ERROR " + method + ": " + ex);
                    WriteError(stdout, id, -32603,
                        new WorkerException("INTERNAL_ERROR",
                            ex.GetType().Name + ": " + ex.Message, false, false,
                            new JObject { ["exceptionType"] = ex.GetType().FullName, ["method"] = method }));
                }
            }

            try { host.Dispose(); }
            catch (Exception ex) { Log("host dispose failed: " + ex.Message); }
            Log("worker exit");
            return 0;
        }

        private static long ComputeMaxRequestBytes()
        {
            long maxInputKb = 1024;
            var raw = Environment.GetEnvironmentVariable("TIA_MCP_MAX_INPUT_KB");
            long parsed;
            if (!string.IsNullOrWhiteSpace(raw) && long.TryParse(raw.Trim(), out parsed) && parsed > 0)
                maxInputKb = Math.Min(parsed, 16 * 1024);
            long limit = maxInputKb * 1024L * 2 + 256L * 1024;
            if (limit < 1024L * 1024) limit = 1024L * 1024;
            if (limit > 40L * 1024 * 1024) limit = 40L * 1024 * 1024;
            return limit;
        }

        /// <summary>
        /// Read one line with a hard size cap. Oversized lines are consumed to
        /// the newline (so the stream stays in sync) and reported via tooLarge.
        /// Returns null on EOF with no data.
        /// </summary>
        private static string ReadLineLimited(StreamReader reader, long maxBytes, out bool tooLarge)
        {
            tooLarge = false;
            var sb = new StringBuilder();
            long approxBytes = 0;
            bool any = false;
            int ch;
            while ((ch = reader.Read()) >= 0)
            {
                any = true;
                if (ch == '\n') break;
                if (ch == '\r') continue;
                approxBytes += ch < 0x80 ? 1 : ch < 0x800 ? 2 : 3;
                if (approxBytes > maxBytes)
                {
                    tooLarge = true;
                    continue; // discard until newline
                }
                sb.Append((char)ch);
            }
            if (!any) return null;
            if (tooLarge) return "";
            return sb.ToString();
        }

        private static int NumericCodeFor(string code)
        {
            switch (code)
            {
                case "VALIDATION_ERROR": return -32602;
                case "UNSUPPORTED": return -32601;
                case "WORKER_UNAVAILABLE": return -32001;
                case "TIMEOUT_UNKNOWN": return -32002;
                default: return -32000;
            }
        }

        private static Assembly ResolveFromApi(ResolveEventArgs e, string apiDir)
        {
            try
            {
                string simpleName = new AssemblyName(e.Name).Name;
                // Simple names only: never let a resolve request traverse paths.
                if (string.IsNullOrEmpty(simpleName) ||
                    simpleName.IndexOfAny(new[] { '/', '\\', ':' }) >= 0)
                    return null;
                if (!VersionProbe.ConfiguredDirIsV21OrLater())
                {
                    var candidate = Path.Combine(apiDir, simpleName + ".dll");
                    if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
                }
                var binCandidate = @"C:\Program Files\Siemens\Automation\Portal V20\bin\" + simpleName + ".dll";
                if (File.Exists(binCandidate)) return Assembly.LoadFrom(binCandidate);
            }
            catch (Exception ex)
            {
                Log("assembly resolve failed for " + e.Name + ": " + ex.Message);
            }
            return null;
        }

        private static void WriteResponse(StreamWriter stdout, JToken id, JObject result)
        {
            var resp = new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id == null ? JValue.CreateNull() : id.DeepClone(),
                ["result"] = result
            };
            lock (WriteLock) stdout.WriteLine(resp.ToString(Newtonsoft.Json.Formatting.None));
        }

        private static void WriteError(StreamWriter stdout, JToken id, int numericCode, WorkerException error)
        {
            var resp = new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id == null ? JValue.CreateNull() : id.DeepClone(),
                ["error"] = new JObject
                {
                    ["code"] = numericCode,
                    ["message"] = error.Message,
                    ["data"] = error.ToData()
                }
            };
            lock (WriteLock) stdout.WriteLine(resp.ToString(Newtonsoft.Json.Formatting.None));
        }

        internal static void Log(string msg)
        {
            try
            {
                Console.Error.WriteLine("[worker " + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + msg);
            }
            catch { }
        }
    }
}
