using System;
using System.IO;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TiaMcp.Worker
{
    /// <summary>
    /// Openness Worker：独立进程（net48 / x64），通过 stdin/stdout 逐行 JSON-RPC 与 MCP Server 通信。
    /// 只允许向 stdout 写协议行；所有日志写 stderr。
    /// </summary>
    internal static class Program
    {
        private static readonly object WriteLock = new object();

        private static int Main(string[] args)
        {
            // 在任何 Siemens 类型被 JIT 之前注册程序集解析（Siemens.Engineering.dll 不复制到输出目录）
            var apiDir = Environment.GetEnvironmentVariable("TIA_OPENNESS_DIR");
            if (string.IsNullOrEmpty(apiDir))
                apiDir = @"C:\Program Files\Siemens\Automation\Portal V20\PublicAPI\V20";
            AppDomain.CurrentDomain.AssemblyResolve += (s, e) => ResolveFromApi(e, apiDir);

            var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
            var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false));
            stdout.AutoFlush = true;

            Log("worker started, pid=" + System.Diagnostics.Process.GetCurrentProcess().Id + ", apiDir=" + apiDir);

            var host = new WorkerHost();
            string line;
            while ((line = stdin.ReadLine()) != null)
            {
                if (line.Trim().Length == 0) continue;

                JObject req;
                try
                {
                    req = JObject.Parse(line);
                }
                catch (Exception ex)
                {
                    Log("bad json ignored: " + ex.Message);
                    continue;
                }

                JToken id = req["id"];
                string method = (string)req["method"];
                JObject parameters = req["params"] as JObject ?? new JObject();

                if (method == "shutdown")
                {
                    WriteResponse(stdout, id, new JObject { ["ok"] = true });
                    try { host.Dispose(); } catch { }
                    break;
                }

                try
                {
                    JObject result = host.Handle(method, parameters);
                    WriteResponse(stdout, id, result);
                }
                catch (Exception ex)
                {
                    Log("ERROR " + method + ": " + ex);
                    WriteError(stdout, id, -32000, ex.GetType().Name + ": " + ex.Message);
                }
            }

            try { host.Dispose(); } catch { }
            Log("worker exit");
            return 0;
        }

        private static Assembly ResolveFromApi(ResolveEventArgs e, string apiDir)
        {
            try
            {
                var simpleName = new AssemblyName(e.Name).Name + ".dll";
                var candidate = Path.Combine(apiDir, simpleName);
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
                candidate = @"C:\Program Files\Siemens\Automation\Portal V20\bin\" + simpleName;
                if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
            }
            catch { }
            return null;
        }

        private static void WriteResponse(StreamWriter stdout, JToken id, JObject result)
        {
            var resp = new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id ?? JValue.CreateNull(),
                ["result"] = result
            };
            lock (WriteLock) stdout.WriteLine(resp.ToString(Formatting.None));
        }

        private static void WriteError(StreamWriter stdout, JToken id, int code, string message)
        {
            var resp = new JObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id ?? JValue.CreateNull(),
                ["error"] = new JObject { ["code"] = code, ["message"] = message }
            };
            lock (WriteLock) stdout.WriteLine(resp.ToString(Formatting.None));
        }

        internal static void Log(string msg)
        {
            try { Console.Error.WriteLine("[worker " + DateTime.Now.ToString("HH:mm:ss.fff") + "] " + msg); } catch { }
        }
    }
}