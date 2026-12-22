using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace TiaMcp.Worker
{
    /// <summary>
    /// Effective worker policy. Base values come from TIA_MCP_* environment
    /// variables (see docs/内部协议-v0.2.md). A handshake policy object may only
    /// tighten the environment policy, never loosen it. Safety/F writes and
    /// safety download are hard-denied regardless of any switch; online,
    /// download and force execution are not implemented in this round at all.
    /// </summary>
    internal sealed class Policy
    {
        public bool ReadOnly;
        public List<string> AllowedRoots = new List<string>();
        public List<string> ExtraAllowedRoots = new List<string>();
        public long MaxProjectCopyBytes;
        public long MaxInputBytes;
        public bool AllowOnline;
        public bool AllowDownload;
        public bool AllowForce;
        public int SessionTtlMinutes;
        public int PlanTtlSeconds;

        public static Policy FromEnvironment()
        {
            var p = new Policy();
            p.ReadOnly = EnvBool("TIA_MCP_READ_ONLY", false);
            p.AllowedRoots = ParseRoots(Environment.GetEnvironmentVariable("TIA_MCP_ALLOWED_ROOTS"));
            p.MaxProjectCopyBytes = EnvLong("TIA_MCP_MAX_PROJECT_COPY_MB", 2048) * 1024L * 1024L;
            p.MaxInputBytes = EnvLong("TIA_MCP_MAX_INPUT_KB", 1024) * 1024L;
            p.AllowOnline = EnvBool("TIA_MCP_ALLOW_ONLINE", false);
            p.AllowDownload = EnvBool("TIA_MCP_ALLOW_DOWNLOAD", false);
            p.AllowForce = EnvBool("TIA_MCP_ALLOW_FORCE", false);
            p.SessionTtlMinutes = (int)EnvLong("TIA_MCP_SESSION_TTL_MIN", 240);
            p.PlanTtlSeconds = (int)EnvLong("TIA_MCP_PLAN_TTL_SEC", 900);
            p.Clamp();
            return p;
        }

        private void Clamp()
        {
            if (MaxProjectCopyBytes < 1024L * 1024L) MaxProjectCopyBytes = 1024L * 1024L;
            if (MaxProjectCopyBytes > 64L * 1024 * 1024 * 1024) MaxProjectCopyBytes = 64L * 1024 * 1024 * 1024;
            if (MaxInputBytes < 1024) MaxInputBytes = 1024;
            if (MaxInputBytes > 16L * 1024 * 1024) MaxInputBytes = 16L * 1024 * 1024;
            if (SessionTtlMinutes < 1) SessionTtlMinutes = 1;
            if (SessionTtlMinutes > 60 * 24 * 7) SessionTtlMinutes = 60 * 24 * 7;
            if (PlanTtlSeconds < 10) PlanTtlSeconds = 10;
            if (PlanTtlSeconds > 86400) PlanTtlSeconds = 86400;
        }

        /// <summary>Apply a handshake policy by tightening only. Returns warnings.</summary>
        public List<string> TightenFromHandshake(JObject policy)
        {
            var warnings = new List<string>();
            if (policy == null) return warnings;
            bool? ro = Guard.GetBoolOrNull(policy, "readOnly");
            if (ro.HasValue)
            {
                if (ro.Value) ReadOnly = true;
                else if (ReadOnly) warnings.Add("handshake policy attempted to clear readOnly; environment policy wins");
            }
            TightenBool(policy, "allowOnline", ref AllowOnline, warnings);
            TightenBool(policy, "allowDownload", ref AllowDownload, warnings);
            TightenBool(policy, "allowForce", ref AllowForce, warnings);

            long? maxCopyMb = Guard.GetLongOrNull(policy, "maxProjectCopyMb");
            if (maxCopyMb.HasValue && maxCopyMb.Value > 0)
                MaxProjectCopyBytes = Math.Min(MaxProjectCopyBytes, maxCopyMb.Value * 1024L * 1024L);
            long? maxInputKb = Guard.GetLongOrNull(policy, "maxInputKb");
            if (maxInputKb.HasValue && maxInputKb.Value > 0)
                MaxInputBytes = Math.Min(MaxInputBytes, maxInputKb.Value * 1024L);
            long? ttl = Guard.GetLongOrNull(policy, "sessionTtlMinutes") ?? Guard.GetLongOrNull(policy, "sessionTtlMin");
            if (ttl.HasValue && ttl.Value > 0)
                SessionTtlMinutes = Math.Min(SessionTtlMinutes, (int)Math.Min(ttl.Value, int.MaxValue));
            long? planTtl = Guard.GetLongOrNull(policy, "planTtlSeconds") ?? Guard.GetLongOrNull(policy, "planTtlSec");
            if (planTtl.HasValue && planTtl.Value > 0)
                PlanTtlSeconds = Math.Min(PlanTtlSeconds, (int)Math.Min(planTtl.Value, int.MaxValue));

            var roots = policy["allowedRoots"] as JArray;
            if (roots != null && roots.Count > 0)
            {
                var parsed = new List<string>();
                foreach (var r in roots)
                {
                    if (r.Type != JTokenType.String)
                        throw WorkerException.Validation("policy.allowedRoots must be an array of strings");
                    parsed.Add(NormalizeRoot((string)r));
                }
                // Both root sets must contain the path: handshake roots are an
                // additional constraint, not a replacement.
                ExtraAllowedRoots = parsed;
            }
            Clamp();
            return warnings;
        }

        private static void TightenBool(JObject policy, string key, ref bool field, List<string> warnings)
        {
            bool? v = Guard.GetBoolOrNull(policy, key);
            if (!v.HasValue) return;
            if (!v.Value) field = false;
            else if (!field) warnings.Add("handshake policy attempted to enable " + key + "; environment policy wins");
        }

        private static bool EnvBool(string name, bool dflt)
        {
            var v = Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(v)) return dflt;
            v = v.Trim();
            return v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase);
        }

        private static long EnvLong(string name, long dflt)
        {
            var v = Environment.GetEnvironmentVariable(name);
            long n;
            if (string.IsNullOrWhiteSpace(v) || !long.TryParse(v.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out n))
                return dflt;
            return n;
        }

        public static List<string> ParseRoots(string raw)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(raw)) return list;
            foreach (var part in raw.Split(';'))
            {
                if (string.IsNullOrWhiteSpace(part)) continue;
                list.Add(NormalizeRoot(part.Trim()));
            }
            return list;
        }

        public static string NormalizeRoot(string root)
        {
            if (string.IsNullOrWhiteSpace(root))
                throw WorkerException.Validation("allowed root must not be empty");
            RejectDevicePath(root, "allowed root");
            string full;
            try { full = Path.GetFullPath(root); }
            catch (Exception ex) { throw WorkerException.Validation("invalid allowed root '" + root + "': " + ex.Message); }
            return TrimTrailingSeparators(full);
        }

        public static string TrimTrailingSeparators(string path)
        {
            if (path.Length <= 3) return path; // keep drive root like C:\
            return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }

        public static bool IsUnderRoot(string fullPath, string root)
        {
            string p = TrimTrailingSeparators(fullPath);
            string r = TrimTrailingSeparators(root);
            if (string.Equals(p, r, StringComparison.OrdinalIgnoreCase)) return true;
            string prefix = r.EndsWith("\\") || r.EndsWith("/") ? r : r + Path.DirectorySeparatorChar;
            return p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }

        public static void RejectDevicePath(string path, string what)
        {
            if (path == null) return;
            if (path.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                path.StartsWith(@"\\.\", StringComparison.Ordinal))
                throw WorkerException.Validation(what + " must not use a device path: " + path);
            // Alternate data streams: a colon anywhere except the drive letter.
            int colon = path.IndexOf(':');
            if (colon > 1)
                throw WorkerException.Validation(what + " must not contain an alternate data stream or embedded colon: " + path);
            foreach (char c in path)
            {
                if (char.IsControl(c))
                    throw WorkerException.Validation(what + " contains control characters");
            }
        }

        /// <summary>Resolve to a full path and enforce allowed roots. Returns full path.</summary>
        public string CheckPathAllowed(string path, string what)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw WorkerException.Validation(what + " is required");
            RejectDevicePath(path, what);
            string full;
            try { full = Path.GetFullPath(path); }
            catch (Exception ex) { throw WorkerException.Validation("invalid " + what + " '" + path + "': " + ex.Message); }
            if (AllowedRoots.Count > 0 && !AllowedRoots.Any(r => IsUnderRoot(full, r)))
                throw WorkerException.PolicyDenied(what + " is outside TIA_MCP_ALLOWED_ROOTS: " + full);
            if (ExtraAllowedRoots.Count > 0 && !ExtraAllowedRoots.Any(r => IsUnderRoot(full, r)))
                throw WorkerException.PolicyDenied(what + " is outside the handshake allowedRoots: " + full);
            return full;
        }

        public void RequireWritable(string operation)
        {
            if (ReadOnly)
                throw WorkerException.PolicyDenied("read-only mode (TIA_MCP_READ_ONLY=1) denies " + operation);
        }

        public JObject ToJson()
        {
            return new JObject
            {
                ["readOnly"] = ReadOnly,
                ["allowedRoots"] = new JArray(AllowedRoots.Cast<object>().ToArray()),
                ["handshakeAllowedRoots"] = new JArray(ExtraAllowedRoots.Cast<object>().ToArray()),
                ["maxProjectCopyMb"] = MaxProjectCopyBytes / (1024 * 1024),
                ["maxInputKb"] = MaxInputBytes / 1024,
                ["allowOnline"] = AllowOnline,
                ["allowDownload"] = AllowDownload,
                ["allowForce"] = AllowForce,
                ["onlineExecutionImplemented"] = false,
                ["downloadExecutionImplemented"] = false,
                ["forceExecutionImplemented"] = false,
                ["safetyWritesHardDenied"] = true,
                ["safetyDownloadHardDenied"] = true,
                ["sessionTtlMinutes"] = SessionTtlMinutes,
                ["planTtlSeconds"] = PlanTtlSeconds
            };
        }
    }

    /// <summary>Input validation, naming, safety-name heuristics and small helpers.</summary>
    internal static class Guard
    {
        private static readonly Regex SafetyName = new Regex(
            @"(?i)(^|[^A-Za-z0-9])safety([^A-Za-z0-9]|$)|^F_(FB|FC|DB|OB|UDT|TYPE|BLOCK|PROGRAM|GROUP)(_|$)|(^|_)F_SAFETY|FAIL[_-]?SAFE|F_PROGRAM",
            RegexOptions.Compiled, TimeSpan.FromSeconds(1));

        private static readonly Regex OnlineMember = new Regex(
            @"(?i)download|upload|goonline|go_online|gooffline|force|unforce|online|connectonline|setonline|startplc|stopplc|warmstart|coldstart",
            RegexOptions.Compiled, TimeSpan.FromSeconds(1));

        private static readonly Regex CredentialMember = new Regex(
            @"(?i)password|passwd|credential|secret|token|privatekey|certificate|auth",
            RegexOptions.Compiled, TimeSpan.FromSeconds(1));

        public static bool IsSafetyLikeName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            try { return SafetyName.IsMatch(name); }
            catch (RegexMatchTimeoutException) { return true; } // fail closed
        }

        public static bool IsOnlineLikeMember(string member)
        {
            if (string.IsNullOrEmpty(member)) return false;
            try { return OnlineMember.IsMatch(member); }
            catch (RegexMatchTimeoutException) { return true; }
        }

        public static bool IsCredentialLikeMember(string member)
        {
            if (string.IsNullOrEmpty(member)) return false;
            try { return CredentialMember.IsMatch(member); }
            catch (RegexMatchTimeoutException) { return true; }
        }

        /// <summary>
        /// Validate a TIA object name that will also be used in file paths or
        /// object paths. Rejects separators and traversal outright; this is the
        /// fix for the v0.1 sourceName path-traversal hole.
        /// </summary>
        public static string ValidateName(string name, string what, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(name))
                throw WorkerException.Validation(what + " is required");
            name = name.Trim();
            if (name.Length > maxLength)
                throw WorkerException.Validation(what + " exceeds " + maxLength + " characters");
            if (name == "." || name == "..")
                throw WorkerException.Validation(what + " must not be '.' or '..'");
            if (name.EndsWith(".") || name.EndsWith(" "))
                throw WorkerException.Validation(what + " must not end with '.' or space");
            foreach (char c in name)
            {
                if (char.IsControl(c) || c == '/' || c == '\\' || c == ':' || c == '*' ||
                    c == '?' || c == '"' || c == '<' || c == '>' || c == '|' || c == '[' || c == ']')
                    throw WorkerException.Validation(what + " contains illegal character '" + c + "': " + name);
            }
            return name;
        }

        /// <summary>PLC tag / declaration identifier: letters, digits, underscore, dot, hyphen, space inside.</summary>
        public static string ValidateIdentifier(string name, string what)
        {
            name = ValidateName(name, what, 128);
            char first = name[0];
            if (!(char.IsLetter(first) || first == '_'))
                throw WorkerException.Validation(what + " must start with a letter or underscore: " + name);
            foreach (char c in name)
            {
                if (!(char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '-' || c == ' '))
                    throw WorkerException.Validation(what + " contains illegal character '" + c + "': " + name);
            }
            return name;
        }

        public static string GetString(JObject p, string key, bool required)
        {
            var t = p == null ? null : p[key];
            if (t == null || t.Type == JTokenType.Null)
            {
                if (required) throw WorkerException.Validation(key + " is required");
                return null;
            }
            if (t.Type != JTokenType.String)
                throw WorkerException.Validation(key + " must be a string");
            var s = (string)t;
            if (required && string.IsNullOrWhiteSpace(s))
                throw WorkerException.Validation(key + " is required");
            return s;
        }

        public static bool GetBool(JObject p, string key, bool dflt)
        {
            var v = GetBoolOrNull(p, key);
            return v.HasValue ? v.Value : dflt;
        }

        public static bool? GetBoolOrNull(JObject p, string key)
        {
            var t = p == null ? null : p[key];
            if (t == null || t.Type == JTokenType.Null) return null;
            if (t.Type != JTokenType.Boolean)
                throw WorkerException.Validation(key + " must be a boolean");
            return (bool)t;
        }

        public static long? GetLongOrNull(JObject p, string key)
        {
            var t = p == null ? null : p[key];
            if (t == null || t.Type == JTokenType.Null) return null;
            if (t.Type != JTokenType.Integer)
                throw WorkerException.Validation(key + " must be an integer");
            return (long)t;
        }

        public static int GetInt(JObject p, string key, int dflt, int min, int max)
        {
            var v = GetLongOrNull(p, key);
            if (!v.HasValue) return dflt;
            if (v.Value < min || v.Value > max)
                throw WorkerException.Validation(key + " must be between " + min + " and " + max);
            return (int)v.Value;
        }

        public static void CheckInputSize(string text, long maxBytes, string what)
        {
            if (text == null) return;
            long bytes = Encoding.UTF8.GetByteCount(text);
            if (bytes > maxBytes)
                throw WorkerException.Validation(what + " is " + bytes + " bytes, exceeding the " + maxBytes +
                    " byte input limit (TIA_MCP_MAX_INPUT_KB)");
        }

        public static string Sha256Hex(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(data);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (var b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        public static string Sha256Hex(string text)
        {
            return Sha256Hex(Encoding.UTF8.GetBytes(text ?? ""));
        }

        public static string Sha256FileHex(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(fs);
                var sb = new StringBuilder(hash.Length * 2);
                foreach (var b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        /// <summary>128-bit random hex id (32 chars) for sessions and plans.</summary>
        public static string New128BitId()
        {
            var bytes = new byte[16];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(bytes);
            var sb = new StringBuilder(32);
            foreach (var b in bytes) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        public static bool Is128BitId(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length != 32) return false;
            foreach (char c in s)
            {
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }

        public static string IsoUtc(DateTime utc)
        {
            return utc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        }

        public static long UnixMs(DateTime utc)
        {
            return (long)(utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        public static string Truncate(string s, int max)
        {
            if (s == null) return null;
            if (s.Length <= max) return s;
            return s.Substring(0, max) + "…[truncated " + (s.Length - max) + " chars]";
        }

        /// <summary>Slice a full item list into a page; returns the page and fills paging fields.</summary>
        public static JArray Page(List<JObject> all, JObject p, JObject result, int defaultLimit, int maxLimit)
        {
            int offset = GetInt(p, "offset", 0, 0, int.MaxValue);
            int limit = GetInt(p, "limit", defaultLimit, 1, maxLimit);
            var page = new JArray();
            for (int i = offset; i < all.Count && page.Count < limit; i++)
                page.Add(all[i]);
            result["count"] = all.Count;
            result["offset"] = offset;
            result["limit"] = limit;
            result["returned"] = page.Count;
            result["truncated"] = offset + page.Count < all.Count;
            return page;
        }
    }
}
