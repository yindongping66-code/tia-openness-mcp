using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using Microsoft.Win32;
using Newtonsoft.Json.Linq;

namespace TiaMcp.Worker
{
    /// <summary>
    /// Installed TIA version detection that never loads a Siemens assembly.
    /// Only filesystem probes (known PublicAPI paths), file-version metadata,
    /// assembly-name metadata (AssemblyName.GetAssemblyName reads the manifest
    /// without loading the assembly into this process) and read-only registry
    /// enumeration are used.
    ///
    /// Architecture note: this Worker is the V20 adapter/host (.NET Framework
    /// 4.8, references Portal V20 Siemens.Engineering.dll). V21/V21.1 use a
    /// modular Openness layout that breaks this binding, so real V21 support
    /// requires a separate adapter/host process. This worker only detects and
    /// reports V21/V21.1 installations; it must not claim real V21 support and
    /// must not load V21 assemblies.
    /// </summary>
    internal static class VersionProbe
    {
        public const string WorkerVersion = "0.2.0-dev";
        public const int ProtocolVersion = 2;
        public const string TargetTiaVersion = "V20";
        public const string DefaultV20ApiDir = @"C:\Program Files\Siemens\Automation\Portal V20\PublicAPI\V20";

        private sealed class Candidate
        {
            public string Version;
            public string ApiDir;
            public string Source;
        }

        public static string ConfiguredApiDir()
        {
            var dir = Environment.GetEnvironmentVariable("TIA_OPENNESS_DIR");
            if (string.IsNullOrWhiteSpace(dir)) return DefaultV20ApiDir;
            return dir.Trim();
        }

        /// <summary>True when the configured API dir clearly points at V21+.</summary>
        public static bool ConfiguredDirIsV21OrLater()
        {
            var dir = ConfiguredApiDir();
            return dir.IndexOf("Portal V21", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   dir.IndexOf(@"\PublicAPI\V21", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   dir.IndexOf("/PublicAPI/V21", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        public static string V20DllPath()
        {
            return Path.Combine(ConfiguredApiDir(), "Siemens.Engineering.dll");
        }

        public static bool V20DllPresent()
        {
            try { return File.Exists(V20DllPath()); }
            catch { return false; }
        }

        private static List<Candidate> Candidates()
        {
            var list = new List<Candidate>();
            var roots = new List<string>();
            foreach (var v in new[] { "ProgramFiles", "ProgramFiles(x86)" })
            {
                var pf = Environment.GetEnvironmentVariable(v);
                if (!string.IsNullOrWhiteSpace(pf)) roots.Add(pf);
            }
            if (roots.Count == 0) roots.Add(@"C:\Program Files");

            // Known PublicAPI layouts. V21/V21.1 assemblies live under
            // PublicAPI\V21\net48 and PublicAPI\V21.1\net48 respectively;
            // detection is report-only and never loads those assemblies here.
            var layouts = new[]
            {
                new[] { "V20", @"Siemens\Automation\Portal V20\PublicAPI\V20" },
                new[] { "V21", @"Siemens\Automation\Portal V21\PublicAPI\V21\net48" },
                new[] { "V21.1", @"Siemens\Automation\Portal V21\PublicAPI\V21.1\net48" },
                new[] { "V21.1", @"Siemens\Automation\Portal V21.1\PublicAPI\V21.1\net48" }
            };
            foreach (var root in roots)
                foreach (var layout in layouts)
                    list.Add(new Candidate
                    {
                        Version = layout[0],
                        ApiDir = Path.Combine(root, layout[1]),
                        Source = "known-path"
                    });

            var configured = ConfiguredApiDir();
            bool already = false;
            foreach (var c in list)
                if (string.Equals(c.ApiDir, configured, StringComparison.OrdinalIgnoreCase)) already = true;
            if (!already)
                list.Insert(0, new Candidate
                {
                    Version = InferVersion(configured),
                    ApiDir = configured,
                    Source = "TIA_OPENNESS_DIR"
                });
            return list;
        }

        private static string InferVersion(string apiDir)
        {
            if (apiDir.IndexOf("V21.1", StringComparison.OrdinalIgnoreCase) >= 0) return "V21.1";
            if (apiDir.IndexOf("Portal V21", StringComparison.OrdinalIgnoreCase) >= 0 ||
                apiDir.IndexOf(@"\PublicAPI\V21", StringComparison.OrdinalIgnoreCase) >= 0) return "V21";
            if (apiDir.IndexOf("Portal V20", StringComparison.OrdinalIgnoreCase) >= 0 ||
                apiDir.IndexOf(@"\PublicAPI\V20", StringComparison.OrdinalIgnoreCase) >= 0) return "V20";
            return "configured";
        }

        private static JObject ProbeCandidate(Candidate c)
        {
            // V20 uses Siemens.Engineering.dll; V21+ is modular
            // (Siemens.Engineering.Base.dll, .Step7.dll, ...). Probe the
            // first known assembly name without loading any of them.
            var dllNames = c.Version == "V20"
                ? new[] { "Siemens.Engineering.dll" }
                : new[] { "Siemens.Engineering.Base.dll", "Siemens.Engineering.Step7.dll", "Siemens.Engineering.dll" };
            string dll = Path.Combine(c.ApiDir, dllNames[0]);
            foreach (var name in dllNames)
            {
                var candidate = Path.Combine(c.ApiDir, name);
                if (File.Exists(candidate)) { dll = candidate; break; }
            }
            bool exists = false;
            long size = 0;
            string fileVersion = null;
            string assemblyVersion = null;
            try
            {
                var fi = new FileInfo(dll);
                exists = fi.Exists;
                if (exists)
                {
                    size = fi.Length;
                    try { fileVersion = FileVersionInfo.GetVersionInfo(dll).FileVersion; } catch { }
                    try { assemblyVersion = AssemblyName.GetAssemblyName(dll).Version.ToString(); } catch { }
                }
            }
            catch { }
            return new JObject
            {
                ["version"] = c.Version,
                ["apiDir"] = c.ApiDir,
                ["dllPath"] = dll,
                ["dllPresent"] = exists,
                ["dllBytes"] = size,
                ["fileVersion"] = fileVersion,
                ["assemblyVersion"] = assemblyVersion,
                ["source"] = c.Source,
                ["realSupportInThisWorker"] = c.Version == "V20" && exists,
                ["note"] = c.Version == "V20"
                    ? "V20 is the real target of this worker (V20 incl. Update 7)."
                    : "Detection only. V21/V21.1 need a separate modular adapter/host; this V20 worker does not load or claim them."
            };
        }

        /// <summary>
        /// Conservative read-only registry enumeration: list Siemens Automation
        /// subkeys that look Portal/TIA related and surface InstallPath-like
        /// values when present. No specific key layout is assumed.
        /// </summary>
        private static JArray ProbeRegistry()
        {
            var arr = new JArray();
            var bases = new[]
            {
                @"SOFTWARE\Siemens\Automation",
                @"SOFTWARE\WOW6432Node\Siemens\Automation"
            };
            foreach (var basePath in bases)
            {
                try
                {
                    using (var baseKey = Registry.LocalMachine.OpenSubKey(basePath))
                    {
                        if (baseKey == null) continue;
                        foreach (var name in baseKey.GetSubKeyNames())
                        {
                            if (arr.Count >= 40) break;
                            var lower = name.ToLowerInvariant();
                            if (!lower.Contains("portal") && !lower.Contains("tia") &&
                                !lower.Contains("openness") && !lower.Contains("automation"))
                                continue;
                            var entry = new JObject
                            {
                                ["key"] = @"HKLM\" + basePath + "\\" + name
                            };
                            try
                            {
                                using (var sub = baseKey.OpenSubKey(name))
                                {
                                    if (sub != null)
                                    {
                                        foreach (var valueName in new[] { "InstallPath", "InstallationPath", "Path", "InstallDir" })
                                        {
                                            var v = sub.GetValue(valueName) as string;
                                            if (!string.IsNullOrWhiteSpace(v)) entry[valueName] = v;
                                        }
                                        var version = sub.GetValue("Version") as string;
                                        if (!string.IsNullOrWhiteSpace(version)) entry["Version"] = version;
                                    }
                                }
                            }
                            catch { }
                            arr.Add(entry);
                        }
                    }
                }
                catch { }
            }
            return arr;
        }

        public static JObject Detect()
        {
            var detected = new JArray();
            bool v20 = false, v21 = false;
            foreach (var c in Candidates())
            {
                var probe = ProbeCandidate(c);
                if ((bool)probe["dllPresent"])
                {
                    detected.Add(probe);
                    if (c.Version == "V20") v20 = true;
                    if (c.Version.StartsWith("V21")) v21 = true;
                }
            }
            return new JObject
            {
                ["targetTiaVersion"] = TargetTiaVersion,
                ["supportedRealVersions"] = new JArray("V20"),
                ["v20Detected"] = v20 || V20DllPresent(),
                ["v21OrLaterDetected"] = v21,
                ["configuredApiDir"] = ConfiguredApiDir(),
                ["configuredDirIsV21OrLater"] = ConfiguredDirIsV21OrLater(),
                ["detectedInstallations"] = detected,
                ["registryHints"] = ProbeRegistry(),
                ["dualHostRequiredForV21"] = true,
                ["architecture"] = "This process is the V20 adapter/host (net48, Portal V20 PublicAPI). " +
                    "V21/V21.1 modular Openness breaks that binding and requires a separate adapter/host process; " +
                    "Server must select the host by detected/project version. V21 real support is NOT claimed here.",
                ["siemensAssembliesRedistributed"] = false
            };
        }

        public static bool HasOpennessGroup(out List<string> groups)
        {
            groups = new List<string>();
            try
            {
                using (var id = WindowsIdentity.GetCurrent())
                {
                    if (id != null && id.Groups != null)
                    {
                        foreach (IdentityReference ir in id.Groups)
                        {
                            try { groups.Add(ir.Translate(typeof(NTAccount)).Value); } catch { }
                        }
                    }
                }
            }
            catch { }
            foreach (var g in groups)
                if (g.IndexOf("Siemens TIA Openness", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }

        public static int TiaPortalProcessCount()
        {
            try
            {
                int n = 0;
                foreach (var pr in Process.GetProcesses())
                {
                    try
                    {
                        if (pr.ProcessName.IndexOf("Siemens.Automation.Portal", StringComparison.OrdinalIgnoreCase) >= 0)
                            n++;
                    }
                    catch { }
                    finally { try { pr.Dispose(); } catch { } }
                }
                return n;
            }
            catch { return -1; }
        }
    }
}
