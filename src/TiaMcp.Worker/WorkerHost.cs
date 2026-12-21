using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Siemens.Engineering;
using Siemens.Engineering.Compiler;
using Siemens.Engineering.HW;
using Siemens.Engineering.HW.Features;
using Siemens.Engineering.SW;
using Siemens.Engineering.SW.Blocks;
using Siemens.Engineering.SW.ExternalSources;
using Siemens.Engineering.SW.Tags;
using Siemens.Engineering.SW.Types;

namespace TiaMcp.Worker
{
    /// <summary>
    /// Real V20 Openness worker host. Single-threaded serial request handling
    /// (TIA Openness requires serial access); one lazy TiaPortal instance.
    ///
    /// Split across partial-class files:
    ///   WorkerHost.cs       dispatch, policy gates, sessions, project + PLC core
    ///   DomainLists.cs      project_context and hardware/network/TO/drive/HMI/library lists
    ///   ReflectionLayer.cs  generic object browse/get + plan/apply/status/rollback
    ///
    /// Safety posture: read-only/allowed-roots/input limits enforced here even
    /// if the Server is bypassed; online/download/force execution is not
    /// implemented; Safety/F writes and safety download are hard-denied.
    /// </summary>
    internal sealed partial class WorkerHost : IDisposable
    {
        private readonly Dictionary<string, Session> _sessions =
            new Dictionary<string, Session>(StringComparer.OrdinalIgnoreCase);
        private readonly List<JObject> _recentlyExpired = new List<JObject>();
        private readonly Dictionary<string, IdempotencyRecord> _idempotency =
            new Dictionary<string, IdempotencyRecord>(StringComparer.Ordinal);
        private readonly Queue<string> _idempotencyOrder = new Queue<string>();
        private readonly string _sandboxRoot;
        private Policy _policy;
        private TiaPortal _tia;
        private long _currentDeadlineUnixMs;
        private bool _disposed;

        private sealed class Session
        {
            public string Id;
            public Project Project;
            public string ProjectName;
            public string ProjectPath;
            public string SourcePath;
            public string TrackingDir;   // sandboxRoot/<sid>: manifest, backups, sources, and (for open) the copy
            public string SandboxDir;    // tracking dir when the project copy lives inside it, else null
            public DateTime CreatedUtc;
            public DateTime LastAccessUtc;
            public DateTime LastManifestWriteUtc;
            public string State;         // open | closed | expired | failed
            public long CopiedBytes;
        }

        private sealed class IdempotencyRecord
        {
            public string Method;
            public string ParamsHash;
            public JObject Result;       // exactly one of Result / ErrorData is set
            public JObject ErrorData;
            public DateTime CreatedUtc;
        }

        internal static readonly string[] AllMethods =
        {
            "handshake", "capabilities", "env_check", "session_list",
            "project_create", "project_open", "project_info", "project_context",
            "list_blocks", "list_tags", "list_types", "create_tags",
            "export_block", "generate_from_scl", "compile",
            "project_save", "project_close",
            "list_hardware", "list_networks", "list_technology_objects", "catalog_find", "probe_to_network",
            "list_drives", "list_hmi", "list_libraries",
            "object_browse", "object_get", "attribute_get",
            "operation_plan", "operation_apply", "operation_status", "operation_rollback",
            "shutdown"
        };

        private static readonly HashSet<string> WriteMethods = new HashSet<string>(StringComparer.Ordinal)
        {
            "project_create", "create_tags", "generate_from_scl", "compile",
            "project_save", "operation_apply", "operation_rollback"
            // project_open only writes a sandbox copy; project_close is handled
            // specially (denied in read-only only when it would save).
        };

        // Deadline + idempotency apply to these as well (session creation and
        // close must not execute late or twice), even though read-only mode
        // treats them specially.
        private static readonly HashSet<string> GuardedMethods = new HashSet<string>(StringComparer.Ordinal)
        {
            "project_create", "project_open", "project_close", "create_tags",
            "generate_from_scl", "compile", "project_save",
            "operation_apply", "operation_rollback"
        };

        public WorkerHost()
        {
            _policy = Policy.FromEnvironment();
            var root = Environment.GetEnvironmentVariable("TIA_MCP_SANDBOX");
            if (string.IsNullOrWhiteSpace(root))
                root = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "TiaMcp", "sessions");
            _sandboxRoot = Policy.TrimTrailingSeparators(Path.GetFullPath(root));
            Directory.CreateDirectory(_sandboxRoot);
        }

        // ---------------------------------------------------------------- dispatch

        public JObject Handle(string method, JObject p)
        {
            if (_disposed)
                throw new WorkerException("WORKER_UNAVAILABLE", "worker is shutting down", true, false, null);
            if (string.IsNullOrWhiteSpace(method))
                throw WorkerException.Validation("method is required");
            if (Array.IndexOf(AllMethods, method) < 0)
                throw new WorkerException("UNSUPPORTED", "unknown method: " + method, false, false,
                    new JObject { ["methods"] = new JArray(AllMethods.Cast<object>().ToArray()) });
            p = p ?? new JObject();

            var meta = p["_meta"] as JObject;
            string operationId = meta == null ? null : Guard.GetString(meta, "operationId", false);
            string idempotencyKey = meta == null ? null : Guard.GetString(meta, "idempotencyKey", false);
            long? deadline = meta == null ? null : Guard.GetLongOrNull(meta, "deadlineUnixMs");
            if (idempotencyKey != null && idempotencyKey.Length > 128)
                throw WorkerException.Validation("_meta.idempotencyKey exceeds 128 characters");

            bool isWrite = GuardedMethods.Contains(method);
            _currentDeadlineUnixMs = deadline.HasValue ? deadline.Value : 0;
            try
            {
                // Expired sessions/sandboxes are cleaned on access and reported
                // by session_list; never clean the session this request targets
                // silently without telling the caller (GetSession reports it).
                CleanupExpiredSessions(method == "session_list" ? null : Guard.GetString(p, "sessionId", false));

                if (WriteMethods.Contains(method))
                    _policy.RequireWritable(method);
                if (isWrite)
                    CheckDeadline(method);
                if (method == "project_close" && _policy.ReadOnly && Guard.GetBool(p, "save", true))
                    throw WorkerException.PolicyDenied(
                        "read-only mode denies project_close with save=true; retry with save=false");

                string paramsHash = null;
                if (isWrite && !string.IsNullOrEmpty(idempotencyKey))
                {
                    paramsHash = HashParamsWithoutMeta(p);
                    IdempotencyRecord prior;
                    if (_idempotency.TryGetValue(idempotencyKey, out prior))
                    {
                        if (prior.Method != method || prior.ParamsHash != paramsHash)
                            throw WorkerException.Conflict(
                                "idempotencyKey was already used for a different request",
                                new JObject { ["idempotencyKey"] = idempotencyKey, ["priorMethod"] = prior.Method });
                        if (prior.ErrorData != null)
                        {
                            var d = (JObject)prior.ErrorData.DeepClone();
                            var details = d["details"] as JObject ?? new JObject();
                            details["idempotentReplay"] = true;
                            throw new WorkerException(
                                (string)d["code"] ?? "INTERNAL_ERROR",
                                (string)d["message"] ?? "replayed failure",
                                d["retryable"] != null && (bool)d["retryable"],
                                d["outcomeUnknown"] != null && (bool)d["outcomeUnknown"],
                                details);
                        }
                        var replay = (JObject)prior.Result.DeepClone();
                        replay["idempotentReplay"] = true;
                        return replay;
                    }
                }

                JObject result;
                try
                {
                    result = Dispatch(method, p);
                }
                catch (WorkerException wex)
                {
                    if (isWrite && !string.IsNullOrEmpty(idempotencyKey))
                        RememberIdempotency(idempotencyKey, method, paramsHash, null, wex.ToData());
                    throw;
                }
                catch (Exception ex)
                {
                    var wrapped = WrapException(method, ex, isWrite);
                    if (isWrite && !string.IsNullOrEmpty(idempotencyKey))
                        RememberIdempotency(idempotencyKey, method, paramsHash, null, wrapped.ToData());
                    throw wrapped;
                }

                if (result == null) result = new JObject();
                if (result["mode"] == null) result["mode"] = "real";
                if (result["mock"] == null) result["mock"] = false;
                if (operationId != null && result["operationId"] == null)
                    result["operationId"] = operationId;
                if (isWrite && !string.IsNullOrEmpty(idempotencyKey))
                    RememberIdempotency(idempotencyKey, method, paramsHash, (JObject)result.DeepClone(), null);
                return result;
            }
            finally
            {
                _currentDeadlineUnixMs = 0;
            }
        }

        private JObject Dispatch(string method, JObject p)
        {
            switch (method)
            {
                case "handshake": return Handshake(p);
                case "capabilities": return Capabilities();
                case "env_check": return EnvCheck();
                case "session_list": return SessionList();
                case "project_create": return ProjectCreate(p);
                case "project_open": return ProjectOpen(p);
                case "project_info": return ProjectInfo(p);
                case "project_context": return ProjectContext(p);
                case "list_blocks": return ListBlocks(p);
                case "list_tags": return ListTags(p);
                case "list_types": return ListTypes(p);
                case "create_tags": return CreateTags(p);
                case "export_block": return ExportBlock(p);
                case "generate_from_scl": return GenerateFromScl(p);
                case "compile": return Compile(p);
                case "project_save": return ProjectSave(p);
                case "project_close": return ProjectClose(p);
                case "list_hardware": return ListDomain(p, "hardware");
                case "catalog_find": return CatalogFind(p);
                case "probe_to_network": return ProbeToNetwork(p);
                case "list_networks": return ListDomain(p, "network");
                case "list_technology_objects": return ListDomain(p, "technology");
                case "list_drives": return ListDomain(p, "drive");
                case "list_hmi": return ListDomain(p, "hmi");
                case "list_libraries": return ListDomain(p, "library");
                case "object_browse": return ObjectBrowse(p);
                case "object_get": return ObjectGet(p);
                case "attribute_get": return AttributeGet(p);
                case "operation_plan": return OperationPlan(p);
                case "operation_apply": return OperationApply(p);
                case "operation_status": return OperationStatus(p);
                case "operation_rollback": return OperationRollback(p);
                case "shutdown": return new JObject { ["ok"] = true };
                default: throw WorkerException.Unsupported("unknown method: " + method);
            }
        }

        private JObject CatalogFind(JObject p)
        {
            string query = Guard.GetString(p, "query", true);
            if (query.Length > 256) throw WorkerException.Validation("query exceeds 256 characters");
            long limit = Guard.GetLongOrNull(p, "limit") ?? 200;
            if (limit < 1 || limit > 1000) throw WorkerException.Validation("limit must be 1..1000");
            var catalogProp = Tia.GetType().GetProperty("HardwareCatalog");
            if (catalogProp == null) throw WorkerException.Unsupported("TiaPortal.HardwareCatalog is not available in this Openness version");
            object catalog = catalogProp.GetValue(Tia, null);
            var find = catalog.GetType().GetMethods().FirstOrDefault(m => m.Name == "Find" && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(string));
            if (find == null) throw WorkerException.Unsupported("HardwareCatalog.Find(string) is not available in this Openness version");
            var entries = new JArray();
            var found = find.Invoke(catalog, new object[] { query }) as System.Collections.IEnumerable;
            if (found != null)
            {
                foreach (object entry in found)
                {
                    if (entries.Count >= limit) break;
                    var item = new JObject();
                    foreach (var prop in entry.GetType().GetProperties())
                    {
                        if (prop.GetIndexParameters().Length > 0) continue;
                        try
                        {
                            object value = prop.GetValue(entry, null);
                            if (value == null) item[prop.Name] = null;
                            else if (value is string || value is bool || value is int || value is long || value is double)
                                item[prop.Name] = JToken.FromObject(value);
                            else item[prop.Name] = value.ToString();
                        }
                        catch { }
                    }
                    entries.Add(item);
                }
            }
            return new JObject { ["ok"] = true, ["query"] = query, ["count"] = entries.Count, ["entries"] = entries };
        }

        private static string HashParamsWithoutMeta(JObject p)
        {
            var clone = (JObject)p.DeepClone();
            clone.Remove("_meta");
            return Guard.Sha256Hex(clone.ToString(Newtonsoft.Json.Formatting.None));
        }

        private void RememberIdempotency(string key, string method, string paramsHash, JObject result, JObject errorData)
        {
            if (!_idempotency.ContainsKey(key))
            {
                _idempotencyOrder.Enqueue(key);
                while (_idempotencyOrder.Count > 128)
                {
                    var old = _idempotencyOrder.Dequeue();
                    _idempotency.Remove(old);
                }
            }
            _idempotency[key] = new IdempotencyRecord
            {
                Method = method,
                ParamsHash = paramsHash,
                Result = result,
                ErrorData = errorData,
                CreatedUtc = DateTime.UtcNow
            };
        }

        private void CheckDeadline(string operation)
        {
            if (_currentDeadlineUnixMs <= 0) return;
            long now = Guard.UnixMs(DateTime.UtcNow);
            if (now > _currentDeadlineUnixMs)
                throw new WorkerException("TIMEOUT_UNKNOWN",
                    "deadline expired before " + operation + " executed; the queued write was not run",
                    true, false,
                    new JObject
                    {
                        ["deadlineUnixMs"] = _currentDeadlineUnixMs,
                        ["nowUnixMs"] = now,
                        ["executed"] = false
                    });
        }

        private static WorkerException WrapException(string method, Exception ex, bool isWrite)
        {
            // Unwrap reflection invocation failures to the real Siemens error.
            var inner = ex;
            while (inner is System.Reflection.TargetInvocationException && inner.InnerException != null)
                inner = inner.InnerException;

            string type = inner.GetType().FullName;
            var details = new JObject { ["exceptionType"] = type, ["method"] = method };
            if (inner is ArgumentException)
                return new WorkerException("VALIDATION_ERROR", inner.Message, false, false, details);
            if (inner is FileNotFoundException || inner is DirectoryNotFoundException)
                return new WorkerException("NOT_FOUND", inner.Message, false, false, details);
            if (inner is UnauthorizedAccessException)
                return new WorkerException("POLICY_DENIED", inner.Message, false, false, details);
            if (inner is InvalidOperationException && !isWrite)
                return new WorkerException("INTERNAL_ERROR", inner.Message, false, false, details);
            // A write that failed midway may have partially applied. Say so.
            return new WorkerException("INTERNAL_ERROR",
                inner.GetType().Name + ": " + inner.Message, false, isWrite, details);
        }

        // ---------------------------------------------------------------- handshake / env

        private JArray DomainsJson()
        {
            Func<string, string, string, string, JObject> domain = (name, read, write, status) => new JObject
            {
                ["name"] = name,
                ["read"] = read,
                ["write"] = write,
                ["status"] = status
            };
            return new JArray
            {
                domain("plc", "R0", "R1-R2 plan/apply for generic writes; curated SCL/tags direct", "real-v20"),
                domain("hardware", "R0 list/browse/attribute_get", "R2 plan/apply create/plug/delete; dynamic attributes read-only", "real-v20-reflection-allowlist"),
                domain("network", "R0 list/browse", "R2 plan/apply subnet/node/IP/IO-system", "real-v20-reflection-allowlist"),
                domain("technology", "R0 list/browse", "R2 plan/apply create/delete TO", "real-v20-reflection-allowlist"),
                domain("drive", "R0 list/browse where exposed by core Openness", "R2 allowlisted only; Startdrive commissioning gaps reported", "partial-gap-reported"),
                domain("hmi", "R0 list/browse where exposed", "R2 allowlisted only", "partial-gap-reported"),
                domain("library", "R0 list/browse", "R2 plan/apply instantiate/import/export where member exists", "real-v20-reflection-allowlist"),
                domain("import_export", "R0 export_block", "R1-R2 plan/apply import/export with path policy", "real-v20-reflection-allowlist"),
                domain("online", "none", "R3 not implemented this round", "unsupported"),
                domain("download", "none", "R3 not implemented; safety download R4 hard-denied", "unsupported"),
                domain("force", "none", "R3 not implemented this round", "unsupported"),
                domain("safety", "R0 list/export with safety flag", "R4 hard-denied", "hard-denied")
            };
        }

        private JObject Handshake(JObject p)
        {
            long? proto = Guard.GetLongOrNull(p, "protocolVersion");
            if (proto.HasValue && proto.Value > VersionProbe.ProtocolVersion)
                throw WorkerException.Unsupported(
                    "client protocolVersion " + proto.Value + " is newer than worker protocol " +
                    VersionProbe.ProtocolVersion,
                    new JObject { ["workerProtocolVersion"] = VersionProbe.ProtocolVersion });
            var warnings = new List<string>();
            if (proto.HasValue && proto.Value < VersionProbe.ProtocolVersion)
                warnings.Add("client protocolVersion " + proto.Value + " is older than worker protocol " +
                             VersionProbe.ProtocolVersion + "; v0.2 fields may be ignored by the client");

            var policyObj = p["policy"] as JObject;
            if (p["policy"] != null && policyObj == null)
                throw WorkerException.Validation("policy must be an object");
            warnings.AddRange(_policy.TightenFromHandshake(policyObj));

            var detect = VersionProbe.Detect();
            if (VersionProbe.ConfiguredDirIsV21OrLater())
                warnings.Add("TIA_OPENNESS_DIR points at V21+; this V20 host will refuse real project operations. " +
                             "A separate V21 adapter/host is required (dual-host architecture).");
            if (!VersionProbe.V20DllPresent())
                warnings.Add("Portal V20 Siemens.Engineering.dll not found at " + VersionProbe.V20DllPath() +
                             "; handshake/env_check still work, project operations will return WORKER_UNAVAILABLE.");

            return new JObject
            {
                ["ok"] = true,
                ["mode"] = "real",
                ["mock"] = false,
                ["protocolVersion"] = VersionProbe.ProtocolVersion,
                ["workerVersion"] = VersionProbe.WorkerVersion,
                ["tiaVersion"] = VersionProbe.TargetTiaVersion,
                ["targetTiaVersion"] = VersionProbe.TargetTiaVersion,
                ["supportedRealVersions"] = new JArray("V20"),
                ["v21RealSupportClaimed"] = false,
                ["domains"] = DomainsJson(),
                ["policy"] = _policy.ToJson(),
                ["methods"] = new JArray(AllMethods.Cast<object>().ToArray()),
                ["versionDetection"] = detect,
                ["warnings"] = new JArray(warnings.Cast<object>().ToArray())
            };
        }

        private JObject Capabilities()
        {
            return new JObject
            {
                ["ok"] = true,
                ["mode"] = "real",
                ["mock"] = false,
                ["protocolVersion"] = VersionProbe.ProtocolVersion,
                ["workerVersion"] = VersionProbe.WorkerVersion,
                ["tiaVersion"] = VersionProbe.TargetTiaVersion,
                ["supportedRealVersions"] = new JArray("V20"),
                ["v21RealSupportClaimed"] = false,
                ["domains"] = DomainsJson(),
                ["policy"] = _policy.ToJson(),
                ["methods"] = new JArray(AllMethods.Cast<object>().ToArray()),
                ["genericLayer"] = new JObject
                {
                    ["objectPathRoot"] = "Project",
                    ["planApplyRollback"] = true,
                    ["allowlistedMethodMembers"] = new JArray(AllowlistedMethodMembers.Cast<object>().ToArray()),
                    ["allowlistedAttributeMembers"] = new JArray(AllowlistedAttributeMembers.Cast<object>().ToArray()),
                    ["curatedActions"] = new JArray(CuratedActions.Cast<object>().ToArray()),
                    ["arbitraryAssemblyOrTypeAccess"] = false,
                    ["staticMembers"] = false,
                    ["internalMembers"] = false,
                    ["credentialMembers"] = false
                },
                ["unsupported"] = new JArray
                {
                    "online execution", "download execution", "force execution",
                    "safety/F writes", "safety download",
                    "GSD/GSDML/HSP catalog installation (no Openness install API; HardwareCatalog.Find is read-only)",
                    "V21/V21.1 real project operations in this host (dual-host required)"
                },
                ["versionDetection"] = VersionProbe.Detect()
            };
        }

        private JObject EnvCheck()
        {
            // Must not touch any Siemens type: detection is filesystem/registry only.
            var detect = VersionProbe.Detect();
            bool dllPresent = VersionProbe.V20DllPresent();
            List<string> groups;
            bool hasGroup = VersionProbe.HasOpennessGroup(out groups);
            int tiaProcs = VersionProbe.TiaPortalProcessCount();
            var checks = new JArray
            {
                new JObject { ["name"] = "v20_openness_dll", ["ok"] = dllPresent, ["detail"] = VersionProbe.V20DllPath() },
                new JObject { ["name"] = "configured_dir_is_v20", ["ok"] = !VersionProbe.ConfiguredDirIsV21OrLater(), ["detail"] = VersionProbe.ConfiguredApiDir() },
                new JObject { ["name"] = "64bit_process", ["ok"] = Environment.Is64BitProcess, ["detail"] = Environment.Is64BitProcess ? "x64" : "worker must run as x64" },
                new JObject { ["name"] = "openness_user_group", ["ok"] = hasGroup, ["detail"] = hasGroup ? "Siemens TIA Openness" : "current user not in 'Siemens TIA Openness' group or not re-logged-in" },
                new JObject { ["name"] = "sandbox_root_writable", ["ok"] = Directory.Exists(_sandboxRoot), ["detail"] = _sandboxRoot }
            };
            bool ok = dllPresent && !VersionProbe.ConfiguredDirIsV21OrLater() && Environment.Is64BitProcess && hasGroup;
            return new JObject
            {
                ["ok"] = ok,
                ["mode"] = "real",
                ["mock"] = false,
                ["protocolVersion"] = VersionProbe.ProtocolVersion,
                ["workerVersion"] = VersionProbe.WorkerVersion,
                ["tiaVersion"] = VersionProbe.TargetTiaVersion,
                ["tiaStarted"] = _tia != null,
                ["opennessDll"] = VersionProbe.V20DllPath(),
                ["opennessDllPresent"] = dllPresent,
                ["is64BitProcess"] = Environment.Is64BitProcess,
                ["user"] = Environment.UserDomainName + "\\" + Environment.UserName,
                ["hasOpennessGroup"] = hasGroup,
                ["tiaPortalProcessCount"] = tiaProcs,
                ["sandboxRoot"] = _sandboxRoot,
                ["clrVersion"] = Environment.Version.ToString(),
                ["policy"] = _policy.ToJson(),
                ["checks"] = checks,
                ["versionDetection"] = detect,
                ["message"] = ok
                    ? "OK (TIA itself is not started by env_check)"
                    : "environment incomplete; see checks[] — project operations will fail until fixed"
            };
        }

        // ---------------------------------------------------------------- sessions / sandbox

        private Session GetSession(JObject p)
        {
            string id = Guard.GetString(p, "sessionId", true);
            Session s;
            if (!_sessions.TryGetValue(id, out s))
            {
                foreach (var expired in _recentlyExpired)
                {
                    if (string.Equals((string)expired["sessionId"], id, StringComparison.OrdinalIgnoreCase))
                        throw new WorkerException("NOT_FOUND",
                            "session expired after " + _policy.SessionTtlMinutes + " idle minutes and was closed: " + id,
                            false, false, new JObject { ["expiredSession"] = expired.DeepClone() });
                }
                throw WorkerException.NotFound("unknown sessionId: " + id);
            }
            s.LastAccessUtc = DateTime.UtcNow;
            if ((s.LastAccessUtc - s.LastManifestWriteUtc).TotalSeconds > 60)
                WriteManifest(s);
            return s;
        }

        private JObject SessionJson(Session s)
        {
            var expires = s.LastAccessUtc.AddMinutes(_policy.SessionTtlMinutes);
            return new JObject
            {
                ["sessionId"] = s.Id,
                ["name"] = s.ProjectName,
                ["state"] = s.State,
                ["mode"] = "real",
                ["mock"] = false,
                ["createdAt"] = Guard.IsoUtc(s.CreatedUtc),
                ["lastAccessAt"] = Guard.IsoUtc(s.LastAccessUtc),
                ["expiresAt"] = Guard.IsoUtc(expires),
                ["sourcePath"] = s.SourcePath,
                ["projectPath"] = s.ProjectPath,
                ["sandboxDir"] = s.SandboxDir,
                ["trackingDir"] = s.TrackingDir,
                ["copiedBytes"] = s.CopiedBytes
            };
        }

        private JObject SessionList()
        {
            var cleanup = CleanupExpiredSandboxes();
            var arr = new JArray();
            foreach (var s in _sessions.Values.OrderBy(x => x.CreatedUtc))
                arr.Add(SessionJson(s));
            return new JObject
            {
                ["count"] = arr.Count,
                ["sessions"] = arr,
                ["recentlyExpired"] = new JArray(_recentlyExpired.Select(x => (object)x.DeepClone()).ToArray()),
                ["sandboxCleanup"] = cleanup,
                ["sessionTtlMinutes"] = _policy.SessionTtlMinutes
            };
        }

        /// <summary>Close idle-expired sessions. The targeted session is excluded so GetSession can report it precisely after expiry handling below.</summary>
        private void CleanupExpiredSessions(string excludeSessionId)
        {
            var now = DateTime.UtcNow;
            var expired = _sessions.Values
                .Where(s => (now - s.LastAccessUtc).TotalMinutes > _policy.SessionTtlMinutes)
                .ToList();
            foreach (var s in expired)
            {
                // Even the targeted session expires; exclusion only avoids
                // double-reporting races in session_list. It is still closed
                // here and GetSession then reports the expiry record.
                _sessions.Remove(s.Id);
                s.State = "expired";
                try { s.Project.Close(); }
                catch (Exception ex) { Program.Log("expire close failed " + s.Id + ": " + ex.Message); }
                WriteManifest(s);
                var record = SessionJson(s);
                record["expiredAt"] = Guard.IsoUtc(now);
                record["note"] = "closed without saving due to idle TTL; sandbox copy retained until sandbox cleanup";
                _recentlyExpired.Add(record);
                while (_recentlyExpired.Count > 32) _recentlyExpired.RemoveAt(0);
                Program.Log("session expired: " + s.Id);
            }
        }

        /// <summary>
        /// Delete expired sandbox tracking dirs. Only directories directly under
        /// the sandbox root, named like a 128-bit session id, carrying a
        /// manifest.json whose sessionId matches the directory name, and not
        /// belonging to an active session, are ever deleted.
        /// </summary>
        private JObject CleanupExpiredSandboxes()
        {
            var deleted = new JArray();
            var skipped = new JArray();
            var errors = new JArray();
            try
            {
                foreach (var dir in Directory.GetDirectories(_sandboxRoot))
                {
                    string name = Path.GetFileName(dir);
                    if (!Guard.Is128BitId(name)) continue;
                    if (_sessions.ContainsKey(name)) continue;
                    string manifestPath = Path.Combine(dir, "manifest.json");
                    if (!File.Exists(manifestPath))
                    {
                        skipped.Add(new JObject { ["dir"] = dir, ["reason"] = "no manifest.json; not manifest-owned, left untouched" });
                        continue;
                    }
                    JObject manifest;
                    try { manifest = JObject.Parse(File.ReadAllText(manifestPath, Encoding.UTF8)); }
                    catch (Exception ex)
                    {
                        skipped.Add(new JObject { ["dir"] = dir, ["reason"] = "unreadable manifest: " + ex.Message });
                        continue;
                    }
                    if (!string.Equals((string)manifest["sessionId"], name, StringComparison.OrdinalIgnoreCase))
                    {
                        skipped.Add(new JObject { ["dir"] = dir, ["reason"] = "manifest sessionId does not match directory name" });
                        continue;
                    }
                    DateTime expires;
                    if (!DateTime.TryParse((string)manifest["expiresAt"], null,
                            System.Globalization.DateTimeStyles.AdjustToUniversal |
                            System.Globalization.DateTimeStyles.AssumeUniversal, out expires))
                    {
                        skipped.Add(new JObject { ["dir"] = dir, ["reason"] = "manifest has no parseable expiresAt" });
                        continue;
                    }
                    if (expires > DateTime.UtcNow) continue;
                    // Final containment check before any recursive delete.
                    string full = Policy.TrimTrailingSeparators(Path.GetFullPath(dir));
                    if (!string.Equals(Path.GetDirectoryName(full), _sandboxRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        skipped.Add(new JObject { ["dir"] = dir, ["reason"] = "not directly under sandbox root" });
                        continue;
                    }
                    try
                    {
                        DeleteDirectorySafe(full);
                        deleted.Add(full);
                    }
                    catch (Exception ex)
                    {
                        errors.Add(new JObject { ["dir"] = full, ["error"] = ex.Message });
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Add(new JObject { ["error"] = ex.Message });
            }
            return new JObject
            {
                ["deleted"] = deleted,
                ["deletedCount"] = deleted.Count,
                ["skipped"] = skipped,
                ["errors"] = errors
            };
        }

        private static void DeleteDirectorySafe(string dir)
        {
            // Refuse to follow reparse points during recursive delete.
            var info = new DirectoryInfo(dir);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("refusing to delete reparse point: " + dir);
            foreach (var sub in Directory.GetDirectories(dir))
            {
                var subInfo = new DirectoryInfo(sub);
                if ((subInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    // Delete the link itself, never its target.
                    Directory.Delete(sub, false);
                }
                else
                {
                    DeleteDirectorySafe(sub);
                }
            }
            foreach (var file in Directory.GetFiles(dir))
            {
                try { File.SetAttributes(file, FileAttributes.Normal); } catch { }
                File.Delete(file);
            }
            Directory.Delete(dir, false);
        }

        private void WriteManifest(Session s)
        {
            try
            {
                Directory.CreateDirectory(s.TrackingDir);
                var manifest = new JObject
                {
                    ["sessionId"] = s.Id,
                    ["mode"] = "real",
                    ["mock"] = false,
                    ["workerVersion"] = VersionProbe.WorkerVersion,
                    ["tiaVersion"] = VersionProbe.TargetTiaVersion,
                    ["projectName"] = s.ProjectName,
                    ["sourcePath"] = s.SourcePath,
                    ["projectPath"] = s.ProjectPath,
                    ["sandboxDir"] = s.SandboxDir,
                    ["createdAt"] = Guard.IsoUtc(s.CreatedUtc),
                    ["lastAccessAt"] = Guard.IsoUtc(s.LastAccessUtc),
                    ["ttlMinutes"] = _policy.SessionTtlMinutes,
                    ["expiresAt"] = Guard.IsoUtc(s.LastAccessUtc.AddMinutes(_policy.SessionTtlMinutes)),
                    ["state"] = s.State,
                    ["copiedBytes"] = s.CopiedBytes
                };
                string path = Path.Combine(s.TrackingDir, "manifest.json");
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, manifest.ToString(Newtonsoft.Json.Formatting.Indented), new UTF8Encoding(false));
                if (File.Exists(path)) File.Delete(path);
                File.Move(tmp, path);
                s.LastManifestWriteUtc = DateTime.UtcNow;
            }
            catch (Exception ex)
            {
                Program.Log("manifest write failed for " + s.Id + ": " + ex.Message);
            }
        }

        private TiaPortal Tia
        {
            get
            {
                if (_tia == null)
                {
                    if (VersionProbe.ConfiguredDirIsV21OrLater())
                        throw WorkerException.Unsupported(
                            "TIA_OPENNESS_DIR points at V21+ (" + VersionProbe.ConfiguredApiDir() +
                            "). This is the V20 host; V21/V21.1 require a separate modular adapter/host. " +
                            "No V21 assembly was loaded.",
                            new JObject { ["dualHostRequired"] = true });
                    if (!VersionProbe.V20DllPresent())
                        throw new WorkerException("WORKER_UNAVAILABLE",
                            "Portal V20 Siemens.Engineering.dll not found at " + VersionProbe.V20DllPath() +
                            ". Install TIA Portal V20 (incl. Update 7) or set TIA_OPENNESS_DIR to its PublicAPI\\V20 directory.",
                            true, false, new JObject { ["expectedDll"] = VersionProbe.V20DllPath() });
                    Program.Log("creating TiaPortal(WithoutUserInterface)...");
                    var sw = Stopwatch.StartNew();
                    _tia = new TiaPortal(TiaPortalMode.WithoutUserInterface);
                    Program.Log("TiaPortal ready in " + sw.Elapsed.TotalSeconds.ToString("0.0") + "s");
                }
                return _tia;
            }
        }

        // ---------------------------------------------------------------- project lifecycle

        private JObject ProjectCreate(JObject p)
        {
            string name = Guard.ValidateName(Guard.GetString(p, "name", true), "project name", 64);
            if (Guard.IsSafetyLikeName(name))
                throw WorkerException.SafetyDenied("refusing to create a safety-named project via Worker: " + name);
            string dir = _policy.CheckPathAllowed(Guard.GetString(p, "directory", true), "project directory");

            string projectFile = Path.Combine(dir, name, name + ".ap20");
            string altProjectFile = Path.Combine(dir, name + ".ap20");
            if (File.Exists(projectFile) || File.Exists(altProjectFile) ||
                (Directory.Exists(Path.Combine(dir, name)) &&
                 Directory.GetFileSystemEntries(Path.Combine(dir, name)).Length > 0))
                throw WorkerException.Conflict(
                    "a project or non-empty directory already exists for '" + name + "' under " + dir,
                    new JObject { ["directory"] = dir, ["name"] = name });
            Directory.CreateDirectory(dir);

            CheckDeadline("project_create");
            Program.Log("creating project " + name + " in " + dir);
            Project proj = Tia.Projects.Create(new DirectoryInfo(dir), name);
            string projPath;
            try
            {
                proj.Save();
                projPath = proj.Path.FullName;
            }
            catch (Exception ex)
            {
                try { proj.Close(); } catch { }
                throw new WorkerException("INTERNAL_ERROR",
                    "project was created but initial save failed: " + ex.Message, false, true,
                    new JObject { ["directory"] = dir, ["name"] = name, ["recovery"] = "inspect " + dir + " manually; a partial project may exist" });
            }
            Program.Log("project created: " + projPath);

            string sid = Guard.New128BitId();
            var now = DateTime.UtcNow;
            var s = new Session
            {
                Id = sid,
                Project = proj,
                ProjectName = proj.Name,
                ProjectPath = projPath,
                SourcePath = null,
                TrackingDir = Path.Combine(_sandboxRoot, sid),
                SandboxDir = null, // created projects live in the caller's directory, never auto-deleted
                CreatedUtc = now,
                LastAccessUtc = now,
                State = "open",
                CopiedBytes = 0
            };
            Directory.CreateDirectory(s.TrackingDir);
            _sessions[sid] = s;
            WriteManifest(s);

            return new JObject
            {
                ["ok"] = true,
                ["sessionId"] = sid,
                ["name"] = proj.Name,
                ["projectPath"] = projPath,
                ["version"] = proj.Version.ToString(),
                ["state"] = s.State,
                ["expiresAt"] = Guard.IsoUtc(now.AddMinutes(_policy.SessionTtlMinutes))
            };
        }

        private JObject ProjectOpen(JObject p)
        {
            string input = _policy.CheckPathAllowed(Guard.GetString(p, "path", true), "project path");

            string ap20;
            if (Directory.Exists(input))
            {
                var files = Directory.GetFiles(input, "*.ap20");
                var v21 = Directory.GetFiles(input, "*.ap21");
                if (files.Length == 0 && v21.Length > 0)
                    throw WorkerException.Unsupported(
                        "directory contains a V21 project (" + Path.GetFileName(v21[0]) +
                        "); this V20 host cannot open it. A separate V21 adapter/host is required.",
                        new JObject { ["dualHostRequired"] = true });
                if (files.Length == 0)
                    throw WorkerException.NotFound("no .ap20 project file in directory: " + input);
                if (files.Length > 1)
                    throw WorkerException.Ambiguous(
                        "directory contains " + files.Length + " .ap20 files; pass the exact project file path",
                        new JObject { ["candidates"] = new JArray(files.Cast<object>().ToArray()) });
                ap20 = files[0];
            }
            else if (File.Exists(input))
            {
                if (input.EndsWith(".ap21", StringComparison.OrdinalIgnoreCase))
                    throw WorkerException.Unsupported(
                        "V21 project files (.ap21) cannot be opened by this V20 host; a separate V21 adapter/host is required.",
                        new JObject { ["dualHostRequired"] = true, ["path"] = input });
                if (!input.EndsWith(".ap20", StringComparison.OrdinalIgnoreCase))
                    throw WorkerException.Validation("project file must end with .ap20: " + input);
                ap20 = input;
            }
            else
            {
                throw WorkerException.NotFound("project file or directory not found: " + input);
            }

            string srcDir = Path.GetDirectoryName(ap20);
            string projName = Path.GetFileNameWithoutExtension(ap20);
            Guard.ValidateName(projName, "project file name", 128);

            // The sandbox copy must never be inside the source tree or vice versa.
            if (Policy.IsUnderRoot(_sandboxRoot, srcDir) || Policy.IsUnderRoot(srcDir, _sandboxRoot))
                throw WorkerException.Conflict(
                    "project source and sandbox root overlap; refusing to copy a tree into itself",
                    new JObject { ["sourceDir"] = srcDir, ["sandboxRoot"] = _sandboxRoot });

            string sid = Guard.New128BitId();
            string trackingDir = Path.Combine(_sandboxRoot, sid);
            string dstDir = Path.Combine(trackingDir, projName);
            var now = DateTime.UtcNow;
            var s = new Session
            {
                Id = sid,
                Project = null,
                ProjectName = projName,
                ProjectPath = Path.Combine(dstDir, Path.GetFileName(ap20)),
                SourcePath = ap20,
                TrackingDir = trackingDir,
                SandboxDir = trackingDir,
                CreatedUtc = now,
                LastAccessUtc = now,
                State = "copying",
                CopiedBytes = 0
            };
            Directory.CreateDirectory(trackingDir);
            WriteManifest(s);

            long copied;
            try
            {
                copied = CopyDirectoryGuarded(srcDir, dstDir, _policy.MaxProjectCopyBytes);
            }
            catch (Exception ex)
            {
                s.State = "failed";
                WriteManifest(s);
                if (ex is WorkerException) throw;
                throw new WorkerException("INTERNAL_ERROR",
                    "sandbox copy failed: " + ex.Message, true, false,
                    new JObject { ["sourcePath"] = ap20, ["sandboxDir"] = trackingDir });
            }
            s.CopiedBytes = copied;
            string dstAp20 = s.ProjectPath;
            if (!File.Exists(dstAp20) || new FileInfo(dstAp20).Length == 0)
            {
                s.State = "failed";
                WriteManifest(s);
                throw new WorkerException("INTERNAL_ERROR",
                    "sandbox copy is missing or empty: " + dstAp20, true, false,
                    new JObject { ["sourcePath"] = ap20, ["sandboxDir"] = trackingDir });
            }

            CheckDeadline("project_open");
            s.State = "opening";
            WriteManifest(s);
            Program.Log("opening project copy: " + dstAp20);
            Project proj;
            try
            {
                proj = Tia.Projects.Open(new FileInfo(dstAp20));
            }
            catch (Exception ex)
            {
                s.State = "failed";
                WriteManifest(s);
                throw new WorkerException("INTERNAL_ERROR",
                    "TIA failed to open the sandbox copy: " + ex.Message, false, false,
                    new JObject
                    {
                        ["sourcePath"] = ap20,
                        ["sandboxDir"] = trackingDir,
                        ["copiedBytes"] = copied,
                        ["note"] = "source project was not modified; sandbox copy retained for diagnosis until TTL cleanup"
                    });
            }

            s.Project = proj;
            s.ProjectName = proj.Name;
            s.State = "open";
            s.LastAccessUtc = DateTime.UtcNow;
            _sessions[sid] = s;
            WriteManifest(s);

            return new JObject
            {
                ["ok"] = true,
                ["sessionId"] = sid,
                ["name"] = proj.Name,
                ["sourcePath"] = ap20,
                ["projectPath"] = dstAp20,
                ["sandboxDir"] = trackingDir,
                ["copiedBytes"] = copied,
                ["state"] = s.State,
                ["expiresAt"] = Guard.IsoUtc(s.LastAccessUtc.AddMinutes(_policy.SessionTtlMinutes)),
                ["note"] = "Openness operates on the sandbox copy; the source project is not modified"
            };
        }

        /// <summary>
        /// Recursive copy with total-size cap and reparse-point refusal.
        /// Pre-scans so an oversized tree fails before copying gigabytes.
        /// </summary>
        private static long CopyDirectoryGuarded(string src, string dst, long maxBytes)
        {
            long total = 0;
            int fileCount = 0;
            ScanTree(src, ref total, ref fileCount, maxBytes);
            CopyTree(src, dst);
            return total;
        }

        private static void ScanTree(string dir, ref long total, ref int fileCount, long maxBytes)
        {
            var info = new DirectoryInfo(dir);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw WorkerException.PolicyDenied(
                    "project tree contains a reparse point (symlink/junction), refusing to copy: " + dir);
            foreach (var file in Directory.GetFiles(dir))
            {
                var fi = new FileInfo(file);
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw WorkerException.PolicyDenied(
                        "project tree contains a reparse-point file, refusing to copy: " + file);
                total += fi.Length;
                fileCount++;
                if (total > maxBytes)
                    throw WorkerException.PolicyDenied(
                        "project copy exceeds the " + (maxBytes / (1024 * 1024)) +
                        " MB limit (TIA_MCP_MAX_PROJECT_COPY_MB) at " + file);
                if (fileCount > 200000)
                    throw WorkerException.PolicyDenied("project tree has more than 200000 files; refusing to copy");
            }
            foreach (var sub in Directory.GetDirectories(dir))
                ScanTree(sub, ref total, ref fileCount, maxBytes);
        }

        private static void CopyTree(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (var file in Directory.GetFiles(src))
                File.Copy(file, Path.Combine(dst, Path.GetFileName(file)), false);
            foreach (var sub in Directory.GetDirectories(src))
                CopyTree(sub, Path.Combine(dst, Path.GetFileName(sub)));
        }

        private JObject ProjectInfo(JObject p)
        {
            var s = GetSession(p);
            var devices = new JArray();
            var plcs = new JArray();
            foreach (Device d in s.Project.Devices)
            {
                var dPlcs = GetPlcsOfDevice(d);
                int itemCount = 0;
                foreach (var item in AllDeviceItems(d.DeviceItems)) itemCount++;
                var entry = new JObject
                {
                    ["name"] = d.Name,
                    ["type"] = d.GetType().FullName,
                    ["deviceItemCount"] = itemCount,
                    ["hasPlc"] = dPlcs.Count > 0,
                    ["plcs"] = new JArray(dPlcs.Select(x => (object)x.Name).ToArray())
                };
                devices.Add(entry);
                foreach (var plc in dPlcs)
                {
                    plcs.Add(new JObject
                    {
                        ["name"] = plc.Name,
                        ["device"] = d.Name,
                        ["blockCount"] = CountBlocks(plc.BlockGroup),
                        ["tagTableCount"] = CountTagTables(plc.TagTableGroup),
                        ["typeCount"] = CountTypes(plc.TypeGroup)
                    });
                }
            }

            return new JObject
            {
                ["sessionId"] = s.Id,
                ["name"] = s.Project.Name,
                ["path"] = s.ProjectPath,
                ["projectPath"] = s.ProjectPath,
                ["version"] = s.Project.Version.ToString(),
                ["sourcePath"] = s.SourcePath,
                ["sandboxDir"] = s.SandboxDir,
                ["state"] = s.State,
                ["createdAt"] = Guard.IsoUtc(s.CreatedUtc),
                ["lastAccessAt"] = Guard.IsoUtc(s.LastAccessUtc),
                ["expiresAt"] = Guard.IsoUtc(s.LastAccessUtc.AddMinutes(_policy.SessionTtlMinutes)),
                ["devices"] = devices,
                ["deviceCount"] = devices.Count,
                ["plcs"] = plcs,
                ["plcCount"] = plcs.Count,
                ["tiaInstanceRunning"] = _tia != null
            };
        }

        private JObject ProjectSave(JObject p)
        {
            var s = GetSession(p);
            CheckDeadline("project_save");
            s.Project.Save();
            s.LastAccessUtc = DateTime.UtcNow;
            WriteManifest(s);
            long size = 0;
            try { size = new FileInfo(s.ProjectPath).Length; } catch { }
            return new JObject
            {
                ["ok"] = true,
                ["sessionId"] = s.Id,
                ["projectPath"] = s.ProjectPath,
                ["projectFileBytes"] = size,
                ["savedAt"] = Guard.IsoUtc(DateTime.UtcNow)
            };
        }

        private JObject ProjectClose(JObject p)
        {
            var s = GetSession(p);
            bool save = Guard.GetBool(p, "save", true);
            if (save)
            {
                _policy.RequireWritable("project_close with save=true");
                CheckDeadline("project_close");
                try { s.Project.Save(); }
                catch (Exception ex)
                {
                    throw new WorkerException("INTERNAL_ERROR",
                        "save before close failed; session remains open: " + ex.Message, true, true,
                        new JObject { ["sessionId"] = s.Id, ["projectPath"] = s.ProjectPath });
                }
            }
            s.Project.Close();
            _sessions.Remove(s.Id);
            s.State = "closed";
            s.LastAccessUtc = DateTime.UtcNow;
            WriteManifest(s);
            return new JObject
            {
                ["ok"] = true,
                ["sessionId"] = s.Id,
                ["projectPath"] = s.ProjectPath,
                ["sandboxDir"] = s.SandboxDir,
                ["saved"] = save,
                ["note"] = "sandbox copy is retained until TTL cleanup; closing never deletes it"
            };
        }

        // ---------------------------------------------------------------- PLC resolution

        private static List<PlcSoftware> GetPlcsOfDevice(Device d)
        {
            // SoftwareContainer hangs off the CPU DeviceItem, not the Device.
            var list = new List<PlcSoftware>();
            foreach (DeviceItem di in AllDeviceItems(d.DeviceItems))
            {
                SoftwareContainer sc = null;
                try { sc = di.GetService<SoftwareContainer>(); } catch { }
                if (sc == null) continue;
                var plc = sc.Software as PlcSoftware;
                if (plc != null && !list.Contains(plc)) list.Add(plc);
            }
            return list;
        }

        private static IEnumerable<DeviceItem> AllDeviceItems(IEnumerable<DeviceItem> items)
        {
            foreach (DeviceItem it in items)
            {
                yield return it;
                foreach (DeviceItem sub in AllDeviceItems(it.DeviceItems)) yield return sub;
            }
        }

        private static List<PlcSoftware> GetPlcs(Session s)
        {
            var list = new List<PlcSoftware>();
            foreach (Device d in s.Project.Devices)
                list.AddRange(GetPlcsOfDevice(d));
            return list;
        }

        /// <summary>
        /// Resolve the target PLC exactly. With multiple PLCs an omitted plc
        /// parameter is an ambiguity error for reads and writes alike; silently
        /// picking the first PLC (v0.1 behavior) can mutate the wrong CPU.
        /// </summary>
        private static PlcSoftware ResolvePlc(Session s, JObject p)
        {
            var plcs = GetPlcs(s);
            if (plcs.Count == 0)
                throw WorkerException.NotFound("project contains no PLC software (add a CPU device first)");
            string name = Guard.GetString(p, "plc", false);
            if (string.IsNullOrWhiteSpace(name))
            {
                if (plcs.Count == 1) return plcs[0];
                throw WorkerException.Ambiguous(
                    "project contains " + plcs.Count + " PLCs; specify 'plc' explicitly",
                    new JObject { ["plcs"] = new JArray(plcs.Select(x => (object)x.Name).ToArray()) });
            }
            name = Guard.ValidateName(name, "plc name", 128);
            var hits = plcs.Where(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (hits.Count == 0)
                throw WorkerException.NotFound("PLC not found: " + name + "; available: " +
                    string.Join(", ", plcs.Select(x => x.Name)));
            if (hits.Count > 1)
                throw WorkerException.Ambiguous("multiple PLCs match name: " + name,
                    new JObject { ["plcs"] = new JArray(plcs.Select(x => (object)x.Name).ToArray()) });
            return hits[0];
        }

        private static int CountBlocks(PlcBlockGroup g)
        {
            int n = g.Blocks.Count;
            foreach (PlcBlockGroup sg in g.Groups) n += CountBlocks(sg);
            return n;
        }

        private static int CountTagTables(PlcTagTableGroup g)
        {
            int n = g.TagTables.Count;
            foreach (PlcTagTableGroup sg in g.Groups) n += CountTagTables(sg);
            return n;
        }

        private static int CountTypes(PlcTypeGroup g)
        {
            int n = g.Types.Count;
            foreach (PlcTypeGroup sg in g.Groups) n += CountTypes(sg);
            return n;
        }

        private static List<PlcBlock> FindBlocks(PlcBlockGroup group, string name, string prefix, List<string> groupPaths)
        {
            var hits = new List<PlcBlock>();
            foreach (PlcBlock b in group.Blocks)
            {
                if (string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    hits.Add(b);
                    if (groupPaths != null) groupPaths.Add(prefix);
                }
            }
            foreach (PlcBlockGroup g in group.Groups)
                hits.AddRange(FindBlocks(g, name, prefix.Length == 0 ? g.Name : prefix + "/" + g.Name, groupPaths));
            return hits;
        }

        private static PlcBlock FindUniqueBlock(PlcSoftware plc, string name)
        {
            var hits = FindBlocks(plc.BlockGroup, name, "", null);
            if (hits.Count == 0) return null;
            if (hits.Count > 1)
                throw WorkerException.Ambiguous(
                    "multiple blocks named '" + name + "' exist in PLC " + plc.Name + "; refusing to guess",
                    new JObject { ["plc"] = plc.Name, ["block"] = name, ["matches"] = hits.Count });
            return hits[0];
        }

        private static List<PlcType> FindTypes(PlcTypeGroup group, string name)
        {
            var hits = new List<PlcType>();
            foreach (PlcType t in group.Types)
                if (string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)) hits.Add(t);
            foreach (PlcTypeGroup g in group.Groups)
                hits.AddRange(FindTypes(g, name));
            return hits;
        }

        // ---------------------------------------------------------------- safety detection

        /// <summary>
        /// Best-effort Safety/F detection: type name, object name, programming
        /// language, group path and dynamic safety attributes via reflection.
        /// Detection failure during a write check fails closed (treated as
        /// safety). Known limit: a safety object with an innocuous name, a
        /// non-safety language string and no exposed safety attribute cannot be
        /// distinguished from a standard object through core Openness; see the
        /// worker report. Standard F_TRIG/F_R_TRIG flip-flops are NOT safety.
        /// </summary>
        internal static bool IsSafetyObject(object obj, string name, string language, string groupPath)
        {
            try
            {
                if (obj != null)
                {
                    string typeName = obj.GetType().FullName ?? "";
                    if (typeName.IndexOf("Safety", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                    foreach (var attr in new[] { "IsSafetyRelated", "SafetyRelated", "IsFailSafe", "IsSafety" })
                    {
                        object v = Reflect.TryGetDynamicAttribute(obj, attr);
                        if (v is bool && (bool)v) return true;
                        if (v != null && string.Equals(v.ToString(), "true", StringComparison.OrdinalIgnoreCase)) return true;
                    }
                }
                if (Guard.IsSafetyLikeName(name)) return true;
                if (!string.IsNullOrEmpty(language) &&
                    (language.IndexOf("Safety", StringComparison.OrdinalIgnoreCase) >= 0 ||
                     language.StartsWith("F_", StringComparison.OrdinalIgnoreCase) ||
                     language.StartsWith("F-", StringComparison.OrdinalIgnoreCase)))
                    return true;
                if (Guard.IsSafetyLikeName(groupPath)) return true;
                return false;
            }
            catch
            {
                return true; // fail closed
            }
        }

        private static bool IsSafetyBlock(PlcBlock b, string groupPath)
        {
            string language = null;
            try { language = b.ProgrammingLanguage.ToString(); } catch { }
            return IsSafetyObject(b, b.Name, language, groupPath);
        }

        private static string BlockGroupPathOf(PlcSoftware plc, PlcBlock target)
        {
            var paths = new List<string>();
            var hits = FindBlocks(plc.BlockGroup, target.Name, "", paths);
            for (int i = 0; i < hits.Count; i++)
                if (object.ReferenceEquals(hits[i], target)) return paths[i];
            return "";
        }

        // ---------------------------------------------------------------- lists

        private JObject ListBlocks(JObject p)
        {
            var s = GetSession(p);
            var plc = ResolvePlc(s, p);
            var all = new List<JObject>();
            CollectBlocks(plc.BlockGroup, "", all, plc.Name);
            var result = new JObject { ["plc"] = plc.Name, ["sessionId"] = s.Id };
            var page = Guard.Page(all, p, result, 500, 5000);
            result["blocks"] = page;
            result["items"] = page.DeepClone();
            return result;
        }

        private static void CollectBlocks(PlcBlockGroup group, string prefix, List<JObject> acc, string plcName)
        {
            foreach (PlcBlock b in group.Blocks)
            {
                string language = null;
                try { language = b.ProgrammingLanguage.ToString(); } catch { }
                bool safety = IsSafetyBlock(b, prefix);
                acc.Add(new JObject
                {
                    ["name"] = b.Name,
                    ["number"] = b.Number.ToString(),
                    ["language"] = language,
                    ["group"] = prefix,
                    ["type"] = b.GetType().FullName,
                    ["domain"] = safety ? "safety" : "plc",
                    ["risk"] = safety ? "R4" : "R0",
                    ["safety"] = safety,
                    ["path"] = new JArray("Project", "PlcSoftware[" + plcName + "]", "Blocks[" + b.Name + "]")
                });
            }
            foreach (PlcBlockGroup g in group.Groups)
                CollectBlocks(g, prefix.Length == 0 ? g.Name : prefix + "/" + g.Name, acc, plcName);
        }

        private JObject ListTags(JObject p)
        {
            var s = GetSession(p);
            var plc = ResolvePlc(s, p);
            var all = new List<JObject>();
            CollectTagTables(plc.TagTableGroup, "", all);
            int totalTags = 0;
            foreach (var t in all) totalTags += (int)t["tagCount"];
            var result = new JObject
            {
                ["plc"] = plc.Name,
                ["sessionId"] = s.Id,
                ["tableCount"] = all.Count,
                ["tagCount"] = totalTags
            };
            var page = Guard.Page(all, p, result, 100, 1000);
            result["tables"] = page;
            result["items"] = page.DeepClone();
            return result;
        }

        private static void CollectTagTables(PlcTagTableGroup group, string prefix, List<JObject> acc)
        {
            foreach (PlcTagTable t in group.TagTables)
            {
                var tags = new JArray();
                int count = 0;
                foreach (PlcTag tag in t.Tags)
                {
                    count++;
                    if (tags.Count >= 1000) continue;
                    string addr = null;
                    try { addr = tag.LogicalAddress == null ? null : tag.LogicalAddress.ToString(); } catch { }
                    tags.Add(new JObject
                    {
                        ["name"] = tag.Name,
                        ["type"] = tag.DataTypeName,
                        ["address"] = addr
                    });
                }
                bool safety = IsSafetyObject(t, t.Name, null, prefix);
                acc.Add(new JObject
                {
                    ["name"] = t.Name,
                    ["group"] = prefix,
                    ["type"] = t.GetType().FullName,
                    ["domain"] = safety ? "safety" : "plc",
                    ["risk"] = safety ? "R4" : "R0",
                    ["safety"] = safety,
                    ["tagCount"] = count,
                    ["tags"] = tags,
                    ["tagsTruncated"] = count > tags.Count
                });
            }
            foreach (PlcTagTableGroup g in group.Groups)
                CollectTagTables(g, prefix.Length == 0 ? g.Name : prefix + "/" + g.Name, acc);
        }

        private JObject ListTypes(JObject p)
        {
            var s = GetSession(p);
            var plc = ResolvePlc(s, p);
            var all = new List<JObject>();
            CollectTypes(plc.TypeGroup, "", all);
            var result = new JObject { ["plc"] = plc.Name, ["sessionId"] = s.Id };
            var page = Guard.Page(all, p, result, 500, 5000);
            result["types"] = page;
            result["items"] = page.DeepClone();
            return result;
        }

        private static void CollectTypes(PlcTypeGroup group, string prefix, List<JObject> acc)
        {
            foreach (PlcType t in group.Types)
            {
                bool safety = IsSafetyObject(t, t.Name, null, prefix);
                acc.Add(new JObject
                {
                    ["name"] = t.Name,
                    ["namespace"] = t.Namespace ?? "",
                    ["group"] = prefix,
                    ["type"] = t.GetType().FullName,
                    ["domain"] = safety ? "safety" : "plc",
                    ["risk"] = safety ? "R4" : "R0",
                    ["safety"] = safety
                });
            }
            foreach (PlcTypeGroup g in group.Groups)
                CollectTypes(g, prefix.Length == 0 ? g.Name : prefix + "/" + g.Name, acc);
        }

        // ---------------------------------------------------------------- create_tags

        private static readonly HashSet<string> ElementaryTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Bool", "Byte", "Word", "DWord", "LWord", "SInt", "Int", "DInt", "LInt",
            "USInt", "UInt", "UDInt", "ULInt", "Real", "LReal", "Char", "WChar",
            "String", "WString", "Time", "LTime", "Date", "Time_Of_Day", "TOD",
            "Date_And_Time", "DT", "S5Time", "DTL", "IEC_TIMER", "IEC_COUNTER"
        };

        private static readonly Regex AddressRegex = new Regex(
            @"^%([IQM])([XBWDL])?(\d{1,6})(?:\.(\d))?$",
            RegexOptions.Compiled, TimeSpan.FromSeconds(1));

        private static readonly Regex ArrayTypeRegex = new Regex(
            @"(?i)^Array\[\s*-?\d+\s*\.\.\s*-?\d+\s*\]\s+of\s+(.+)$",
            RegexOptions.Compiled, TimeSpan.FromSeconds(1));

        private static readonly Regex StringTypeRegex = new Regex(
            @"(?i)^(W?String)\[\s*\d{1,3}\s*\]$",
            RegexOptions.Compiled, TimeSpan.FromSeconds(1));

        private sealed class TagSpec
        {
            public string Name;
            public string Type;
            public string Address;
        }

        private static void ValidateTagType(PlcSoftware plc, string type, string tagName)
        {
            string t = type.Trim();
            if (t.Length == 0 || t.Length > 128)
                throw WorkerException.Validation("tag '" + tagName + "' has an invalid data type: '" + type + "'");
            if (Guard.IsSafetyLikeName(t))
                throw WorkerException.SafetyDenied("tag '" + tagName + "' uses a safety-like data type: " + t);
            if (ElementaryTypes.Contains(t)) return;
            if (StringTypeRegex.IsMatch(t)) return;
            var arrayMatch = ArrayTypeRegex.Match(t);
            if (arrayMatch.Success)
            {
                ValidateTagType(plc, arrayMatch.Groups[1].Value.Trim(), tagName);
                return;
            }
            // Quoted or bare UDT name must exist in this PLC.
            string bare = t.Trim('"');
            if (FindTypes(plc.TypeGroup, bare).Count > 0) return;
            throw WorkerException.Validation(
                "tag '" + tagName + "' data type '" + type + "' is not an elementary type and no such UDT exists in PLC " +
                plc.Name + " (checked before any mutation)");
        }

        private static void ValidateTagAddress(TagSpec spec)
        {
            var m = AddressRegex.Match(spec.Address.Trim());
            if (!m.Success)
                throw WorkerException.Validation(
                    "tag '" + spec.Name + "' address '" + spec.Address +
                    "' is not a valid logical address (expected e.g. %I0.0, %QW10, %MD100)");
            string size = m.Groups[2].Value.ToUpperInvariant();
            bool hasBit = m.Groups[4].Success;
            if (hasBit)
            {
                int bit = int.Parse(m.Groups[4].Value);
                if (bit < 0 || bit > 7)
                    throw WorkerException.Validation("tag '" + spec.Name + "' bit address must be 0-7: " + spec.Address);
                if (size.Length > 0 && size != "X")
                    throw WorkerException.Validation("tag '" + spec.Name + "' address mixes size '" + size + "' with a bit offset: " + spec.Address);
            }
            string type = spec.Type.Trim();
            bool isBool = string.Equals(type, "Bool", StringComparison.OrdinalIgnoreCase);
            if (isBool && !hasBit && size != "X")
                throw WorkerException.Validation("Bool tag '" + spec.Name + "' needs a bit address like %I0.0: " + spec.Address);
            if (!isBool && hasBit)
                throw WorkerException.Validation("non-Bool tag '" + spec.Name + "' must not use a bit address: " + spec.Address);
            var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "Byte", "B" }, { "Char", "B" }, { "SInt", "B" }, { "USInt", "B" },
                { "Word", "W" }, { "Int", "W" }, { "UInt", "W" }, { "WChar", "W" },
                { "DWord", "D" }, { "DInt", "D" }, { "UDInt", "D" }, { "Real", "D" }, { "Time", "D" },
                { "LWord", "L" }, { "LInt", "L" }, { "ULInt", "L" }, { "LReal", "L" }, { "LTime", "L" }
            };
            string want;
            if (size.Length > 0 && expected.TryGetValue(type, out want) && size != want)
                throw WorkerException.Validation(
                    "tag '" + spec.Name + "' type " + type + " does not match address size '" + size +
                    "' (expected '" + want + "'): " + spec.Address);
        }

        private static List<KeyValuePair<string, PlcTagTable>> AllTagTables(PlcTagTableGroup group, string prefix)
        {
            var list = new List<KeyValuePair<string, PlcTagTable>>();
            foreach (PlcTagTable t in group.TagTables)
                list.Add(new KeyValuePair<string, PlcTagTable>(prefix, t));
            foreach (PlcTagTableGroup g in group.Groups)
                list.AddRange(AllTagTables(g, prefix.Length == 0 ? g.Name : prefix + "/" + g.Name));
            return list;
        }

        private JObject CreateTags(JObject p)
        {
            var s = GetSession(p);
            var plc = ResolvePlc(s, p);
            string tableName = Guard.GetString(p, "table", false);
            if (string.IsNullOrWhiteSpace(tableName)) tableName = "AI_Tags";
            tableName = Guard.ValidateIdentifier(tableName, "tag table name");
            if (Guard.IsSafetyLikeName(tableName))
                throw WorkerException.SafetyDenied("refusing to write tags into a safety-like table: " + tableName);

            var arr = p["tags"] as JArray;
            if (arr == null || arr.Count == 0)
                throw WorkerException.Validation("tags is required (array of {name, type, address})");
            if (arr.Count > 1000)
                throw WorkerException.Validation("tags exceeds 1000 entries per request");
            Guard.CheckInputSize(arr.ToString(Newtonsoft.Json.Formatting.None), _policy.MaxInputBytes, "tags input");

            // ---- full prevalidation before any mutation ----
            var specs = new List<TagSpec>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenAddresses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in arr)
            {
                var t = item as JObject;
                if (t == null)
                    throw WorkerException.Validation("each tag must be an object {name, type, address}");
                string rawAddress = Guard.GetString(t, "address", false);
                var spec = new TagSpec
                {
                    Name = Guard.ValidateIdentifier(Guard.GetString(t, "name", true), "tag name"),
                    Type = Guard.GetString(t, "type", true).Trim(),
                    // Address is optional at the MCP surface; when omitted TIA
                    // is asked to create the tag without a logical address.
                    Address = string.IsNullOrWhiteSpace(rawAddress) ? "" : rawAddress.Trim()
                };
                if (Guard.IsSafetyLikeName(spec.Name))
                    throw WorkerException.SafetyDenied("refusing to create safety-like tag: " + spec.Name);
                if (!seenNames.Add(spec.Name))
                    throw WorkerException.Validation("duplicate tag name in request: " + spec.Name);
                string priorTag;
                if (spec.Address.Length > 0 && seenAddresses.TryGetValue(spec.Address, out priorTag))
                    throw WorkerException.Validation(
                        "tags '" + priorTag + "' and '" + spec.Name + "' share address " + spec.Address);
                if (spec.Address.Length > 0) seenAddresses[spec.Address] = spec.Name;
                ValidateTagType(plc, spec.Type, spec.Name);
                if (spec.Address.Length > 0) ValidateTagAddress(spec);
                specs.Add(spec);
            }

            var allTables = AllTagTables(plc.TagTableGroup, "");
            PlcTagTable table = null;
            foreach (var kv in allTables)
                if (string.Equals(kv.Value.Name, tableName, StringComparison.OrdinalIgnoreCase))
                    table = kv.Value;
            if (table != null && IsSafetyObject(table, table.Name, null, ""))
                throw WorkerException.SafetyDenied("target tag table is safety-related: " + tableName);

            var existing = new JArray();
            var toCreate = new List<TagSpec>();
            foreach (var spec in specs)
            {
                PlcTagTable owner = null;
                foreach (var kv in allTables)
                {
                    if (kv.Value.Tags.Find(spec.Name) != null) { owner = kv.Value; break; }
                }
                if (owner == null)
                {
                    toCreate.Add(spec);
                }
                else if (table != null && object.ReferenceEquals(owner, table))
                {
                    existing.Add(spec.Name); // idempotent skip, never overwrite
                }
                else
                {
                    throw WorkerException.Conflict(
                        "tag '" + spec.Name + "' already exists in table '" + owner.Name +
                        "'; refusing to create a duplicate in '" + tableName + "' (nothing was created)",
                        new JObject { ["tag"] = spec.Name, ["existingTable"] = owner.Name, ["targetTable"] = tableName });
                }
            }

            // ---- mutation, with partial-failure rollback attempt ----
            CheckDeadline("create_tags");
            bool tableCreated = false;
            if (table == null)
            {
                table = plc.TagTableGroup.TagTables.Create(tableName);
                tableCreated = true;
            }
            var created = new JArray();
            var createdTags = new List<PlcTag>();
            try
            {
                foreach (var spec in toCreate)
                {
                    var tag = table.Tags.Create(spec.Name, spec.Type, spec.Address);
                    createdTags.Add(tag);
                    string addr = null;
                    try { addr = tag.LogicalAddress == null ? null : tag.LogicalAddress.ToString(); } catch { }
                    created.Add(new JObject { ["name"] = tag.Name, ["type"] = tag.DataTypeName, ["address"] = addr });
                }
            }
            catch (Exception ex)
            {
                var rolledBack = new JArray();
                var rollbackFailed = new JArray();
                foreach (var tag in createdTags)
                {
                    if (Reflect.TryDelete(tag)) rolledBack.Add(tag.Name);
                    else rollbackFailed.Add(tag.Name);
                }
                throw new WorkerException("INTERNAL_ERROR",
                    "create_tags failed partway: " + ex.Message, false, rollbackFailed.Count > 0,
                    new JObject
                    {
                        ["plc"] = plc.Name,
                        ["table"] = table.Name,
                        ["tableCreated"] = tableCreated,
                        ["createdBeforeFailure"] = created,
                        ["rolledBack"] = rolledBack,
                        ["rollbackFailed"] = rollbackFailed,
                        ["existing"] = existing,
                        ["recovery"] = rollbackFailed.Count > 0
                            ? "tags in rollbackFailed remain in table " + table.Name + "; delete them manually in TIA Portal if unwanted"
                            : "all tags created by this request were rolled back"
                    });
            }

            return new JObject
            {
                ["ok"] = true,
                ["sessionId"] = s.Id,
                ["plc"] = plc.Name,
                ["table"] = table.Name,
                ["tableCreated"] = tableCreated,
                ["created"] = created,
                ["existing"] = existing
            };
        }

        // ---------------------------------------------------------------- export_block

        private JObject ExportBlock(JObject p)
        {
            var s = GetSession(p);
            var plc = ResolvePlc(s, p);
            string name = Guard.ValidateName(Guard.GetString(p, "blockName", true), "block name", 128);
            var block = FindUniqueBlock(plc, name);
            if (block == null)
                throw WorkerException.NotFound("block not found in PLC " + plc.Name + ": " + name);
            bool safety = IsSafetyBlock(block, BlockGroupPathOf(plc, block));

            string tmp = Path.Combine(Path.GetTempPath(), "tiamcp_export_" + Guard.New128BitId() + ".xml");
            try
            {
                block.Export(new FileInfo(tmp), ExportOptions.WithDefaults);
                var fi = new FileInfo(tmp);
                if (!fi.Exists || fi.Length == 0)
                    throw new WorkerException("INTERNAL_ERROR", "block export produced no file: " + name, true, false, null);
                string xml = File.ReadAllText(tmp, Encoding.UTF8);
                var result = new JObject
                {
                    ["ok"] = true,
                    ["sessionId"] = s.Id,
                    ["plc"] = plc.Name,
                    ["name"] = block.Name,
                    ["number"] = block.Number.ToString(),
                    ["language"] = block.ProgrammingLanguage.ToString(),
                    ["safety"] = safety,
                    ["xmlBytes"] = fi.Length,
                    ["xmlSha256"] = Guard.Sha256Hex(xml),
                    ["xml"] = xml
                };
                if (safety)
                    result["warnings"] = new JArray("exported block is safety-related; read-only export only, writes are hard-denied");
                return result;
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        // ---------------------------------------------------------------- generate_from_scl

        private string BackupBlock(Session s, PlcBlock b)
        {
            string dir = Path.Combine(s.TrackingDir, "backups");
            Directory.CreateDirectory(dir);
            string safe = b.Name;
            foreach (char c in Path.GetInvalidFileNameChars()) safe = safe.Replace(c, '_');
            string path = Path.Combine(dir, safe + "_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff") +
                                       "_" + Guard.New128BitId().Substring(0, 8) + ".xml");
            b.Export(new FileInfo(path), ExportOptions.WithDefaults);
            VerifyBackupFile(path, b.Name);
            Program.Log("backup block " + b.Name + " -> " + path);
            return path;
        }

        private static void VerifyBackupFile(string path, string objectName)
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length == 0)
                throw new WorkerException("INTERNAL_ERROR",
                    "backup of '" + objectName + "' is missing or empty: " + path, false, false, null);
            // Well-formed XML check so a truncated export cannot pass as a backup.
            var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
            using (var reader = XmlReader.Create(path, settings))
            {
                while (reader.Read()) { }
            }
        }

        private JObject BackupJson(string name, string path)
        {
            return new JObject
            {
                ["name"] = name,
                ["backupPath"] = path,
                ["bytes"] = new FileInfo(path).Length,
                ["sha256"] = Guard.Sha256FileHex(path),
                ["verified"] = true
            };
        }

        private JObject GenerateFromScl(JObject p)
        {
            var s = GetSession(p);
            var plc = ResolvePlc(s, p);
            string scl = Guard.GetString(p, "scl", true);
            Guard.CheckInputSize(scl, _policy.MaxInputBytes, "SCL input");
            bool overwrite = Guard.GetBool(p, "overwrite", false);
            string sourceName = Guard.GetString(p, "sourceName", false);
            if (string.IsNullOrWhiteSpace(sourceName))
                sourceName = "AI_Source_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
            // Path-traversal fix: sourceName becomes a file name, so it must be
            // a plain identifier with no separators (v0.1 allowed ../ escape).
            sourceName = Guard.ValidateIdentifier(sourceName, "source name");

            // Fail-closed declaration parsing (comments/strings stripped,
            // quoted names supported, duplicates/malformed/no declaration deny).
            var decls = SclParser.ParseDeclarations(scl);
            if (SclParser.HasSafetyMarker(scl))
                throw WorkerException.SafetyDenied("SCL contains a safety marker (SAFETY/F_SCL/F_LAD/F_FBD); generation is hard-denied");
            foreach (var d in decls)
            {
                if (Guard.IsSafetyLikeName(d.Name))
                    throw WorkerException.SafetyDenied("declared " + d.Kind + " name is safety-like: " + d.Name);
            }

            // Conflict analysis across blocks AND types (shared PLC namespace).
            var conflicts = new JArray();
            var conflictBlocks = new List<PlcBlock>();
            var conflictTypes = new List<PlcType>();
            foreach (var d in decls)
            {
                var blockHits = FindBlocks(plc.BlockGroup, d.Name, "", null);
                var typeHits = FindTypes(plc.TypeGroup, d.Name);
                if (blockHits.Count > 1 || typeHits.Count > 1)
                    throw WorkerException.Ambiguous(
                        "multiple existing objects named '" + d.Name + "' in PLC " + plc.Name + "; refusing to generate",
                        new JObject { ["name"] = d.Name, ["blockMatches"] = blockHits.Count, ["typeMatches"] = typeHits.Count });
                if (blockHits.Count == 1)
                {
                    var existing = blockHits[0];
                    if (IsSafetyBlock(existing, BlockGroupPathOf(plc, existing)))
                        throw WorkerException.SafetyDenied(
                            "existing block '" + d.Name + "' is safety-related; overwrite/generation is hard-denied");
                    if (d.IsType)
                        throw WorkerException.Conflict(
                            "TYPE '" + d.Name + "' conflicts with an existing block of the same name; rename one of them",
                            new JObject { ["name"] = d.Name, ["existingKind"] = "block" });
                    conflicts.Add(new JObject { ["name"] = d.Name, ["kind"] = d.Kind, ["existingKind"] = "block" });
                    conflictBlocks.Add(existing);
                }
                if (typeHits.Count == 1)
                {
                    var existingType = typeHits[0];
                    if (IsSafetyObject(existingType, existingType.Name, null, ""))
                        throw WorkerException.SafetyDenied(
                            "existing type '" + d.Name + "' is safety-related; overwrite/generation is hard-denied");
                    if (!d.IsType)
                        throw WorkerException.Conflict(
                            d.Kind + " '" + d.Name + "' conflicts with an existing UDT of the same name; rename one of them",
                            new JObject { ["name"] = d.Name, ["existingKind"] = "type" });
                    conflicts.Add(new JObject { ["name"] = d.Name, ["kind"] = d.Kind, ["existingKind"] = "type" });
                    conflictTypes.Add(existingType);
                }
            }

            if (conflicts.Count > 0 && !overwrite)
            {
                return new JObject
                {
                    ["ok"] = false,
                    ["errorCode"] = "CONFLICT",
                    ["error"] = "declared object(s) already exist; refusing to overwrite (retry with overwrite=true to back up and replace)",
                    ["sessionId"] = s.Id,
                    ["plc"] = plc.Name,
                    ["declared"] = DeclaredJson(decls),
                    ["conflicts"] = conflicts
                };
            }

            // Backup everything that would be replaced, verify, only then delete.
            var backups = new JArray();
            if (overwrite && conflicts.Count > 0)
            {
                CheckDeadline("generate_from_scl (backup phase)");
                foreach (var b in conflictBlocks)
                {
                    string path;
                    try { path = BackupBlock(s, b); }
                    catch (Exception ex)
                    {
                        throw new WorkerException("INTERNAL_ERROR",
                            "backup of block '" + b.Name + "' failed; overwrite aborted before any deletion: " + ex.Message,
                            false, false, new JObject { ["backups"] = backups });
                    }
                    backups.Add(BackupJson(b.Name, path));
                }
                foreach (var t in conflictTypes)
                {
                    string safeTypeName = t.Name;
                    foreach (char c in Path.GetInvalidFileNameChars()) safeTypeName = safeTypeName.Replace(c, '_');
                    string path = Path.Combine(s.TrackingDir, "backups",
                        safeTypeName + "_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff") + ".xml");
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    if (!Reflect.TryExport(t, path))
                        throw WorkerException.Unsupported(
                            "cannot export existing UDT '" + t.Name + "' for backup; overwrite aborted before any deletion",
                            new JObject { ["backups"] = backups });
                    try { VerifyBackupFile(path, t.Name); }
                    catch (Exception ex)
                    {
                        throw new WorkerException("INTERNAL_ERROR",
                            "backup verification of UDT '" + t.Name + "' failed; overwrite aborted: " + ex.Message,
                            false, false, new JObject { ["backups"] = backups });
                    }
                    backups.Add(BackupJson(t.Name, path));
                }

                CheckDeadline("generate_from_scl (delete phase)");
                var deleted = new JArray();
                try
                {
                    foreach (var b in conflictBlocks) { b.Delete(); deleted.Add(b.Name); }
                    foreach (var t in conflictTypes)
                    {
                        if (!Reflect.TryDelete(t))
                            throw new InvalidOperationException("delete of UDT '" + t.Name + "' is not available via reflection");
                        deleted.Add(t.Name);
                    }
                }
                catch (Exception ex)
                {
                    throw new WorkerException("INTERNAL_ERROR",
                        "deleting replaced object(s) failed partway: " + ex.Message, false, true,
                        new JObject
                        {
                            ["backups"] = backups,
                            ["deleted"] = deleted,
                            ["recovery"] = "generation did not run; restore deleted objects by importing the backup XML " +
                                           "(operation_plan curated import) or manually in TIA Portal"
                        });
                }
            }

            // External source: never delete an existing source silently. Use a
            // unique name and report the rename.
            string effectiveSourceName = sourceName;
            string renamedFrom = null;
            if (plc.ExternalSourceGroup.ExternalSources.Find(effectiveSourceName) != null)
            {
                renamedFrom = sourceName;
                effectiveSourceName = sourceName + "_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss") +
                                      "_" + Guard.New128BitId().Substring(0, 6);
                if (plc.ExternalSourceGroup.ExternalSources.Find(effectiveSourceName) != null)
                    throw WorkerException.Conflict(
                        "external source '" + sourceName + "' already exists and a unique replacement name also collided; nothing was generated",
                        new JObject { ["sourceName"] = sourceName, ["backups"] = backups });
            }

            string srcDir = Path.Combine(s.TrackingDir, "sources");
            Directory.CreateDirectory(srcDir);
            string srcPath = Path.Combine(srcDir, effectiveSourceName + ".scl");
            // Defense in depth: the resolved file must stay inside srcDir.
            if (!Policy.IsUnderRoot(Path.GetFullPath(srcPath), Path.GetFullPath(srcDir)))
                throw WorkerException.Validation("source file path escapes the session sources directory");
            File.WriteAllText(srcPath, scl, new UTF8Encoding(true));
            string sclSha = Guard.Sha256FileHex(srcPath);

            CheckDeadline("generate_from_scl (generate phase)");
            PlcExternalSource ext;
            try
            {
                ext = plc.ExternalSourceGroup.ExternalSources.CreateFromFile(effectiveSourceName, srcPath);
            }
            catch (Exception ex)
            {
                throw new WorkerException("INTERNAL_ERROR",
                    "CreateFromFile for external source '" + effectiveSourceName + "' failed: " + ex.Message,
                    false, backups.Count > 0,
                    new JObject
                    {
                        ["sourceName"] = effectiveSourceName,
                        ["sourceFile"] = srcPath,
                        ["backups"] = backups,
                        ["recovery"] = backups.Count > 0
                            ? "replaced objects were already deleted; restore from backups[] if generation cannot be retried"
                            : "no project objects were changed"
                    });
            }

            try
            {
                ext.GenerateBlocksFromSource();
            }
            catch (Exception ex)
            {
                throw new WorkerException("INTERNAL_ERROR",
                    "GenerateBlocksFromSource failed: " + ex.Message, false, true,
                    new JObject
                    {
                        ["sourceName"] = effectiveSourceName,
                        ["sourceFile"] = srcPath,
                        ["declared"] = DeclaredJson(decls),
                        ["blocksNowExisting"] = ExistingDeclaredJson(plc, decls),
                        ["backups"] = backups,
                        ["recovery"] = "some declared objects may have been created; inspect blocksNowExisting, " +
                                       "fix the SCL and regenerate, or restore backups[] via curated import"
                    });
            }

            // Post-generation verification: every declaration must now exist.
            var existingNow = ExistingDeclaredJson(plc, decls);
            var missing = new JArray();
            foreach (var d in decls)
            {
                bool found = d.IsType
                    ? FindTypes(plc.TypeGroup, d.Name).Count == 1
                    : FindBlocks(plc.BlockGroup, d.Name, "", null).Count == 1;
                if (!found) missing.Add(d.Name);
            }
            if (missing.Count > 0)
            {
                throw new WorkerException("INTERNAL_ERROR",
                    "generation reported success but declared object(s) are missing afterwards",
                    false, true,
                    new JObject
                    {
                        ["sourceName"] = effectiveSourceName,
                        ["sourceFile"] = srcPath,
                        ["declared"] = DeclaredJson(decls),
                        ["missing"] = missing,
                        ["blocksNowExisting"] = existingNow,
                        ["backups"] = backups,
                        ["recovery"] = "inspect the external source in TIA Portal; do not assume the SCL was applied"
                    });
            }

            var result = new JObject
            {
                ["ok"] = true,
                ["sessionId"] = s.Id,
                ["plc"] = plc.Name,
                ["sourceName"] = effectiveSourceName,
                ["sourceFile"] = srcPath,
                ["sclSha256"] = sclSha,
                ["declared"] = DeclaredJson(decls),
                ["blocksNowExisting"] = existingNow,
                ["backups"] = backups,
                ["verified"] = true,
                ["note"] = "blocks generated and verified present; call compile to check for errors"
            };
            if (renamedFrom != null)
            {
                result["sourceRenamedFrom"] = renamedFrom;
                result["warnings"] = new JArray(
                    "external source '" + renamedFrom + "' already existed and was left untouched; generated from '" +
                    effectiveSourceName + "' instead");
            }
            return result;
        }

        private static JArray DeclaredJson(List<SclParser.Decl> decls)
        {
            var arr = new JArray();
            foreach (var d in decls)
                arr.Add(new JObject { ["name"] = d.Name, ["kind"] = d.Kind });
            return arr;
        }

        private static JArray ExistingDeclaredJson(PlcSoftware plc, List<SclParser.Decl> decls)
        {
            var arr = new JArray();
            foreach (var d in decls)
            {
                if (d.IsType)
                {
                    var hits = FindTypes(plc.TypeGroup, d.Name);
                    if (hits.Count == 1)
                        arr.Add(new JObject { ["name"] = hits[0].Name, ["kind"] = "TYPE", ["namespace"] = hits[0].Namespace ?? "" });
                }
                else
                {
                    var hits = FindBlocks(plc.BlockGroup, d.Name, "", null);
                    if (hits.Count == 1)
                        arr.Add(new JObject
                        {
                            ["name"] = hits[0].Name,
                            ["kind"] = d.Kind,
                            ["number"] = hits[0].Number.ToString(),
                            ["language"] = hits[0].ProgrammingLanguage.ToString()
                        });
                }
            }
            return arr;
        }

        // ---------------------------------------------------------------- compile

        private static int StateRank(string state)
        {
            switch (state)
            {
                case "Error": return 3;
                case "Warning": return 2;
                case "Information": return 1;
                case "Success": return 0;
                default: return -1; // unknown
            }
        }

        private JObject Compile(JObject p)
        {
            var s = GetSession(p);
            string blockName = Guard.GetString(p, "blockName", false);
            var results = new List<KeyValuePair<string, CompilerResult>>();
            string scope;

            if (!string.IsNullOrWhiteSpace(blockName))
            {
                blockName = Guard.ValidateName(blockName, "block name", 128);
                // Exact scope: block compile requires an explicit PLC when the
                // project has several (ResolvePlc enforces this).
                var plc = ResolvePlc(s, p);
                var block = FindUniqueBlock(plc, blockName);
                if (block == null)
                    throw WorkerException.NotFound("block not found in PLC " + plc.Name + ": " + blockName);
                if (IsSafetyBlock(block, BlockGroupPathOf(plc, block)))
                    throw WorkerException.SafetyDenied(
                        "compiling safety block '" + blockName + "' via Worker is hard-denied; compile in TIA Portal under the safety workflow");
                var cp = TryGetCompilable(block);
                if (cp == null)
                    throw WorkerException.Unsupported(
                        "block '" + blockName + "' exposes no ICompilable service; refusing to fall back to a wider compile scope",
                        new JObject { ["plc"] = plc.Name, ["block"] = blockName });
                scope = "block";
                CheckDeadline("compile");
                results.Add(new KeyValuePair<string, CompilerResult>(plc.Name + "/" + block.Name, cp.Compile()));
            }
            else if (!string.IsNullOrWhiteSpace(Guard.GetString(p, "plc", false)))
            {
                var plc = ResolvePlc(s, p);
                var cp = TryGetCompilable(plc);
                if (cp == null)
                    throw WorkerException.Unsupported(
                        "PLC '" + plc.Name + "' exposes no ICompilable service; refusing per-block fallback that would misreport scope",
                        new JObject { ["plc"] = plc.Name });
                scope = "plc";
                CheckDeadline("compile");
                results.Add(new KeyValuePair<string, CompilerResult>(plc.Name, cp.Compile()));
            }
            else
            {
                var plcs = GetPlcs(s);
                if (plcs.Count == 0)
                    throw WorkerException.NotFound("project contains no PLC software to compile");
                scope = "allPlcs";
                foreach (var plc in plcs)
                {
                    var cp = TryGetCompilable(plc);
                    if (cp == null)
                        throw WorkerException.Unsupported(
                            "PLC '" + plc.Name + "' exposes no ICompilable service; aborting all-PLC compile rather than reporting partial scope as success",
                            new JObject { ["plc"] = plc.Name, ["compiledSoFar"] = new JArray(results.Select(r => (object)r.Key).ToArray()) });
                    CheckDeadline("compile");
                    results.Add(new KeyValuePair<string, CompilerResult>(plc.Name, cp.Compile()));
                }
            }

            if (results.Count == 0)
                throw new WorkerException("INTERNAL_ERROR", "compile produced no results; not reporting success", true, true, null);

            int err = 0, warn = 0, worst = 0;
            bool unknownState = false;
            var msgs = new JArray();
            var targets = new JArray();
            foreach (var kv in results)
            {
                targets.Add(kv.Key);
                err += kv.Value.ErrorCount;
                warn += kv.Value.WarningCount;
                string state = kv.Value.State.ToString();
                int rank = StateRank(state);
                if (rank < 0) unknownState = true;
                else if (rank > worst) worst = rank;
                foreach (CompilerResultMessage m in kv.Value.Messages)
                    AppendMessage(m, msgs, 0);
                if (msgs.Count > 2000) break;
            }

            string overall = unknownState ? "Unknown"
                : worst == 3 ? "Error"
                : worst == 2 ? "Warning"
                : worst == 1 ? "Information" : "Success";
            bool ok = !unknownState && err == 0 && overall != "Error";
            var result = new JObject
            {
                ["ok"] = ok,
                ["sessionId"] = s.Id,
                ["scope"] = scope,
                ["targets"] = targets,
                ["state"] = overall,
                ["errorCount"] = err,
                ["warningCount"] = warn,
                ["messages"] = msgs,
                ["messagesTruncated"] = msgs.Count > 2000
            };
            if (unknownState)
                result["warnings"] = new JArray("compiler returned an unrecognized state; treating the result as not successful");
            return result;
        }

        private static ICompilable TryGetCompilable(IEngineeringServiceProvider item)
        {
            try { return item.GetService<ICompilable>(); }
            catch { return null; }
        }

        private static void AppendMessage(CompilerResultMessage m, JArray acc, int depth)
        {
            if (acc.Count > 2000 || depth > 10) return;
            acc.Add(new JObject
            {
                ["state"] = m.State.ToString(),
                ["path"] = m.Path,
                ["description"] = Guard.Truncate(m.Description, 2000),
                ["errorCount"] = m.ErrorCount,
                ["warningCount"] = m.WarningCount
            });
            foreach (CompilerResultMessage c in m.Messages)
                AppendMessage(c, acc, depth + 1);
        }

        // ---------------------------------------------------------------- dispose

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var s in _sessions.Values.ToList())
            {
                try { s.Project.Close(); }
                catch (Exception ex) { Program.Log("close failed: " + ex.Message); }
                s.State = "closed";
                WriteManifest(s);
            }
            _sessions.Clear();
            if (_tia != null)
            {
                try { _tia.Dispose(); }
                catch (Exception ex) { Program.Log("tia dispose failed: " + ex.Message); }
                _tia = null;
            }
        }
    }
}
