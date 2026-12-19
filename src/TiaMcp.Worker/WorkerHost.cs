using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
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
    /// 单线程顺序处理请求（TIA Openness 本就要求串行）。
    /// TiaPortal 实例懒加载，整个进程只创建一个；项目句柄按 sessionId 管理。
    /// </summary>
    internal sealed class WorkerHost : IDisposable
    {
        private readonly Dictionary<string, Session> _sessions = new Dictionary<string, Session>(StringComparer.OrdinalIgnoreCase);
        private readonly string _sandboxRoot;
        private TiaPortal _tia;

        private sealed class Session
        {
            public string Id;
            public Project Project;
            public string ProjectPath;
            public string SourcePath;
            public string SandboxDir;
        }

        private static readonly Regex BlockDecl = new Regex(
            @"(?im)^\s*(FUNCTION_BLOCK|FUNCTION|ORGANIZATION_BLOCK|DATA_BLOCK|TYPE)\s+""?([A-Za-z_][A-Za-z0-9_.]*)""?",
            RegexOptions.Compiled);

        public WorkerHost()
        {
            var root = Environment.GetEnvironmentVariable("TIA_MCP_SANDBOX");
            if (string.IsNullOrWhiteSpace(root))
                root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TiaMcp", "sessions");
            _sandboxRoot = root;
            Directory.CreateDirectory(_sandboxRoot);
        }

        public JObject Handle(string method, JObject p)
        {
            switch (method)
            {
                case "env_check": return EnvCheck();
                case "session_list": return SessionList();
                case "project_create": return ProjectCreate(p);
                case "project_open": return ProjectOpen(p);
                case "project_info": return ProjectInfo(p);
                case "list_blocks": return ListBlocks(p);
                case "list_tags": return ListTags(p);
                case "list_types": return ListTypes(p);
                case "create_tags": return CreateTags(p);
                case "export_block": return ExportBlock(p);
                case "generate_from_scl": return GenerateFromScl(p);
                case "compile": return Compile(p);
                case "project_save": return ProjectSave(p);
                case "project_close": return ProjectClose(p);
                default: throw new InvalidOperationException("unknown method: " + method);
            }
        }

        // ---------------------------------------------------------------- env / session

        private JObject EnvCheck()
        {
            var asm = typeof(TiaPortal).Assembly;
            var groups = new List<string>();
            using (var id = WindowsIdentity.GetCurrent())
            {
                if (id != null)
                {
                    foreach (IdentityReference ir in id.Groups)
                    {
                        try { groups.Add(ir.Translate(typeof(NTAccount)).Value); } catch { }
                    }
                }
            }
            bool hasGroup = groups.Any(g => g.IndexOf("Siemens TIA Openness", StringComparison.OrdinalIgnoreCase) >= 0);
            int tiaProcs = 0;
            try
            {
                tiaProcs = Process.GetProcesses().Count(pr =>
                    pr.ProcessName.IndexOf("Siemens.Automation.Portal", StringComparison.OrdinalIgnoreCase) >= 0);
            }
            catch { }

            return new JObject
            {
                ["ok"] = hasGroup,
                ["tiaVersion"] = "V20",
                ["opennessDll"] = asm.Location,
                ["opennessDllVersion"] = asm.GetName().Version.ToString(),
                ["is64BitProcess"] = Environment.Is64BitProcess,
                ["user"] = Environment.UserDomainName + "\\" + Environment.UserName,
                ["hasOpennessGroup"] = hasGroup,
                ["tiaPortalProcessCount"] = tiaProcs,
                ["sandboxRoot"] = _sandboxRoot,
                ["clrVersion"] = Environment.Version.ToString(),
                ["message"] = hasGroup ? "OK" : "当前用户不在 Siemens TIA Openness 组，或尚未重新登录"
            };
        }

        private JObject SessionList()
        {
            var arr = new JArray();
            foreach (var kv in _sessions)
            {
                arr.Add(new JObject
                {
                    ["sessionId"] = kv.Value.Id,
                    ["name"] = kv.Value.Project.Name,
                    ["projectPath"] = kv.Value.ProjectPath
                });
            }
            return new JObject { ["count"] = arr.Count, ["sessions"] = arr };
        }

        private Session GetSession(JObject p)
        {
            var id = (string)p["sessionId"];
            Session s;
            if (string.IsNullOrEmpty(id) || !_sessions.TryGetValue(id, out s))
                throw new InvalidOperationException("unknown or missing sessionId: " + id);
            return s;
        }

        private TiaPortal Tia
        {
            get
            {
                if (_tia == null)
                {
                    Program.Log("creating TiaPortal(WithoutUserInterface)...");
                    var sw = Stopwatch.StartNew();
                    _tia = new TiaPortal(TiaPortalMode.WithoutUserInterface);
                    Program.Log("TiaPortal ready in " + sw.Elapsed.TotalSeconds.ToString("0.0") + "s");
                }
                return _tia;
            }
        }

        // ---------------------------------------------------------------- project

        private JObject ProjectCreate(JObject p)
        {
            string name = (string)p["name"];
            string dir = (string)p["directory"];
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("name is required");
            if (string.IsNullOrWhiteSpace(dir)) throw new ArgumentException("directory is required");
            Directory.CreateDirectory(dir);

            Program.Log("creating project " + name + " in " + dir);
            Project proj = Tia.Projects.Create(new DirectoryInfo(dir), name);
            proj.Save();
            string projPath = proj.Path.FullName;
            Program.Log("project created: " + projPath);

            string sid = NewSessionId();
            var s = new Session { Id = sid, Project = proj, ProjectPath = projPath, SourcePath = null, SandboxDir = Path.GetDirectoryName(projPath) };
            _sessions[sid] = s;

            return new JObject
            {
                ["ok"] = true,
                ["sessionId"] = sid,
                ["name"] = proj.Name,
                ["projectPath"] = projPath,
                ["version"] = proj.Version.ToString()
            };
        }

        private JObject ProjectOpen(JObject p)
        {
            string input = (string)p["path"];
            if (string.IsNullOrWhiteSpace(input)) throw new ArgumentException("path is required");

            string ap20;
            if (Directory.Exists(input))
            {
                var files = Directory.GetFiles(input, "*.ap20");
                if (files.Length == 0) throw new FileNotFoundException("目录下没有 .ap20 工程文件: " + input);
                ap20 = files[0];
            }
            else if (File.Exists(input) && input.EndsWith(".ap20", StringComparison.OrdinalIgnoreCase))
            {
                ap20 = input;
            }
            else
            {
                throw new FileNotFoundException("找不到工程文件或目录: " + input);
            }

            string srcDir = Path.GetDirectoryName(ap20);
            string projName = Path.GetFileNameWithoutExtension(ap20);
            string sid = NewSessionId();
            string dstDir = Path.Combine(_sandboxRoot, sid, projName);
            CopyDirectory(srcDir, dstDir);
            string dstAp20 = Path.Combine(dstDir, Path.GetFileName(ap20));

            Program.Log("opening project copy: " + dstAp20);
            Project proj = Tia.Projects.Open(new FileInfo(dstAp20));

            var s = new Session
            {
                Id = sid,
                Project = proj,
                ProjectPath = dstAp20,
                SourcePath = ap20,
                SandboxDir = Path.Combine(_sandboxRoot, sid)
            };
            _sessions[sid] = s;

            return new JObject
            {
                ["ok"] = true,
                ["sessionId"] = sid,
                ["name"] = proj.Name,
                ["sourcePath"] = ap20,
                ["projectPath"] = dstAp20,
                ["note"] = "Openness 操作的是沙箱副本，不会改动源工程"
            };
        }

        private JObject ProjectInfo(JObject p)
        {
            var s = GetSession(p);
            var devices = new JArray();
            foreach (Device d in s.Project.Devices)
            {
                var dPlcs = GetPlcsOfDevice(d);
                if (dPlcs.Count == 0)
                {
                    devices.Add(new JObject { ["name"] = d.Name, ["hasPlc"] = false, ["plc"] = null, ["blockCount"] = 0 });
                }
                else
                {
                    foreach (var plc in dPlcs)
                    {
                        devices.Add(new JObject
                        {
                            ["name"] = d.Name,
                            ["hasPlc"] = true,
                            ["plc"] = plc.Name,
                            ["blockCount"] = CountBlocks(plc.BlockGroup)
                        });
                    }
                }
            }

            return new JObject
            {
                ["sessionId"] = s.Id,
                ["name"] = s.Project.Name,
                ["path"] = s.ProjectPath,
                ["version"] = s.Project.Version.ToString(),
                ["sourcePath"] = s.SourcePath,
                ["devices"] = devices,
                ["tiaInstanceRunning"] = _tia != null
            };
        }

        private JObject ProjectSave(JObject p)
        {
            var s = GetSession(p);
            s.Project.Save();
            return new JObject { ["ok"] = true, ["projectPath"] = s.ProjectPath };
        }

        private JObject ProjectClose(JObject p)
        {
            var s = GetSession(p);
            bool save = p["save"] == null || (bool)p["save"];
            if (save) s.Project.Save();
            s.Project.Close();
            _sessions.Remove(s.Id);
            return new JObject { ["ok"] = true, ["projectPath"] = s.ProjectPath, ["sandboxDir"] = s.SandboxDir };
        }

        // ---------------------------------------------------------------- plc / blocks

        private static List<PlcSoftware> GetPlcsOfDevice(Device d)
        {
            // SoftwareContainer 挂在 CPU 的 DeviceItem 上（不是 Device 本身），需递归遍历 DeviceItems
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

        private static PlcSoftware ResolvePlc(Session s, JObject p)
        {
            var plcs = GetPlcs(s);
            if (plcs.Count == 0) throw new InvalidOperationException("项目中没有找到 PLC（需要先在项目中添加 CPU 设备）");
            var name = (string)p["plc"];
            if (string.IsNullOrEmpty(name)) return plcs[0];
            var hit = plcs.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (hit == null)
                throw new InvalidOperationException("找不到 PLC: " + name + "，可选: " + string.Join(", ", plcs.Select(x => x.Name)));
            return hit;
        }

        private JObject ListBlocks(JObject p)
        {
            var s = GetSession(p);
            var plc = ResolvePlc(s, p);
            var blocks = new JArray();
            CollectBlocks(plc.BlockGroup, "", blocks);
            return new JObject { ["plc"] = plc.Name, ["count"] = blocks.Count, ["blocks"] = blocks };
        }

        private JObject ListTags(JObject p)
        {
            var s = GetSession(p);
            var plc = ResolvePlc(s, p);
            var tables = new JArray();
            CollectTagTables(plc.TagTableGroup, "", tables);
            int total = 0;
            foreach (JObject t in tables) total += (int)t["tagCount"];
            return new JObject { ["plc"] = plc.Name, ["tableCount"] = tables.Count, ["tagCount"] = total, ["tables"] = tables };
        }

        private static void CollectTagTables(PlcTagTableGroup group, string prefix, JArray acc)
        {
            foreach (PlcTagTable t in group.TagTables)
            {
                var tags = new JArray();
                foreach (PlcTag tag in t.Tags)
                {
                    string addr = null;
                    try { addr = tag.LogicalAddress == null ? null : tag.LogicalAddress.ToString(); } catch { }
                    tags.Add(new JObject
                    {
                        ["name"] = tag.Name,
                        ["type"] = tag.DataTypeName,
                        ["address"] = addr
                    });
                }
                acc.Add(new JObject
                {
                    ["name"] = t.Name,
                    ["group"] = prefix,
                    ["tagCount"] = tags.Count,
                    ["tags"] = tags
                });
            }
            foreach (PlcTagTableGroup g in group.Groups)
                CollectTagTables(g, prefix.Length == 0 ? g.Name : prefix + "/" + g.Name, acc);
        }

        private JObject ListTypes(JObject p)
        {
            var s = GetSession(p);
            var plc = ResolvePlc(s, p);
            var arr = new JArray();
            CollectTypes(plc.TypeGroup, "", arr);
            return new JObject { ["plc"] = plc.Name, ["count"] = arr.Count, ["types"] = arr };
        }

        private static void CollectTypes(PlcTypeGroup group, string prefix, JArray acc)
        {
            foreach (PlcType t in group.Types)
            {
                acc.Add(new JObject
                {
                    ["name"] = t.Name,
                    ["namespace"] = t.Namespace ?? "",
                    ["group"] = prefix
                });
            }
            foreach (PlcTypeGroup g in group.Groups)
                CollectTypes(g, prefix.Length == 0 ? g.Name : prefix + "/" + g.Name, acc);
        }

        private static void CollectBlocks(PlcBlockGroup group, string prefix, JArray acc)
        {
            foreach (PlcBlock b in group.Blocks)
            {
                acc.Add(new JObject
                {
                    ["name"] = b.Name,
                    ["number"] = b.Number.ToString(),
                    ["language"] = b.ProgrammingLanguage.ToString(),
                    ["group"] = prefix
                });
            }
            foreach (PlcBlockGroup g in group.Groups)
            {
                CollectBlocks(g, prefix.Length == 0 ? g.Name : prefix + "/" + g.Name, acc);
            }
        }

        private static int CountBlocks(PlcBlockGroup g)
        {
            int n = g.Blocks.Count;
            foreach (PlcBlockGroup sg in g.Groups) n += CountBlocks(sg);
            return n;
        }

        private static PlcBlock FindBlock(PlcBlockGroup group, string name)
        {
            foreach (PlcBlock b in group.Blocks)
                if (string.Equals(b.Name, name, StringComparison.OrdinalIgnoreCase)) return b;
            foreach (PlcBlockGroup g in group.Groups)
            {
                var r = FindBlock(g, name);
                if (r != null) return r;
            }
            return null;
        }

        private JObject CreateTags(JObject p)
        {
            var s = GetSession(p);
            var plc = ResolvePlc(s, p);
            string tableName = (string)p["table"];
            if (string.IsNullOrWhiteSpace(tableName)) tableName = "AI_Tags";
            var arr = p["tags"] as JArray;
            if (arr == null || arr.Count == 0) throw new ArgumentException("tags is required (array of {name, type, address})");

            PlcTagTable table = plc.TagTableGroup.TagTables.Find(tableName);
            bool tableCreated = false;
            if (table == null)
            {
                table = plc.TagTableGroup.TagTables.Create(tableName);
                tableCreated = true;
            }

            var created = new JArray();
            var existing = new JArray();
            foreach (var item in arr)
            {
                var t = item as JObject;
                if (t == null) throw new ArgumentException("each tag must be an object {name, type, address}");
                string name = (string)t["name"];
                string type = (string)t["type"];
                string addr = (string)t["address"];
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(type) || string.IsNullOrWhiteSpace(addr))
                    throw new ArgumentException("each tag needs name, type, address");
                if (table.Tags.Find(name) != null) { existing.Add(name); continue; }
                var tag = table.Tags.Create(name, type, addr);
                string tagAddr = null;
                try { tagAddr = tag.LogicalAddress == null ? null : tag.LogicalAddress.ToString(); } catch { }
                created.Add(new JObject { ["name"] = tag.Name, ["type"] = tag.DataTypeName, ["address"] = tagAddr });
            }

            return new JObject
            {
                ["ok"] = true,
                ["plc"] = plc.Name,
                ["table"] = table.Name,
                ["tableCreated"] = tableCreated,
                ["created"] = created,
                ["existing"] = existing
            };
        }

        private JObject ExportBlock(JObject p)
        {
            var s = GetSession(p);
            var plc = ResolvePlc(s, p);
            string name = (string)p["blockName"];
            if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("blockName is required");
            var block = FindBlock(plc.BlockGroup, name);
            if (block == null) throw new InvalidOperationException("找不到块: " + name);

            string tmp = Path.Combine(Path.GetTempPath(), "tiamcp_export_" + Guid.NewGuid().ToString("N") + ".xml");
            try
            {
                block.Export(new FileInfo(tmp), ExportOptions.WithDefaults);
                string xml = File.ReadAllText(tmp, Encoding.UTF8);
                return new JObject
                {
                    ["name"] = block.Name,
                    ["number"] = block.Number.ToString(),
                    ["language"] = block.ProgrammingLanguage.ToString(),
                    ["xml"] = xml
                };
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        private JObject GenerateFromScl(JObject p)
        {
            var s = GetSession(p);
            var plc = ResolvePlc(s, p);
            string scl = (string)p["scl"];
            if (string.IsNullOrWhiteSpace(scl)) throw new ArgumentException("scl is required");
            bool overwrite = p["overwrite"] != null && (bool)p["overwrite"];
            string sourceName = (string)p["sourceName"];
            if (string.IsNullOrWhiteSpace(sourceName)) sourceName = "AI_Source_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");

            // 1) 解析源里声明的块名，做覆盖保护
            var declared = new List<string>();
            foreach (Match m in BlockDecl.Matches(scl))
            {
                var n = m.Groups[2].Value;
                if (!declared.Contains(n, StringComparer.OrdinalIgnoreCase)) declared.Add(n);
            }

            var conflicts = new List<string>();
            foreach (var n in declared)
                if (FindBlock(plc.BlockGroup, n) != null) conflicts.Add(n);

            if (conflicts.Count > 0 && !overwrite)
            {
                return new JObject
                {
                    ["ok"] = false,
                    ["error"] = "以下块已存在，拒绝覆盖（确认后可传 overwrite=true）",
                    ["conflicts"] = new JArray(conflicts.Cast<object>().ToArray())
                };
            }
            var backups = new JArray();
            if (overwrite)
            {
                foreach (var n in conflicts)
                {
                    var b = FindBlock(plc.BlockGroup, n);
                    if (b == null) continue;
                    // 覆盖前块级备份：备份失败则中止覆盖（异常向外抛），绝不无备份删除
                    string backupPath;
                    try { backupPath = BackupBlock(s, b); }
                    catch (Exception ex)
                    {
                        throw new InvalidOperationException("覆盖前备份块 " + n + " 失败，已中止覆盖: " + ex.Message);
                    }
                    backups.Add(new JObject { ["name"] = b.Name, ["backupPath"] = backupPath });
                    try { b.Delete(); } catch (Exception ex) { Program.Log("delete " + n + " failed: " + ex.Message); }
                }
            }

            // 2) 写 SCL 源文件（UTF-8 BOM，兼容中文注释）
            string srcDir = Path.Combine(_sandboxRoot, s.Id, "sources");
            Directory.CreateDirectory(srcDir);
            string srcPath = Path.Combine(srcDir, sourceName + ".scl");
            File.WriteAllText(srcPath, scl, new UTF8Encoding(true));

            // 3) 外部源 → 生成块
            var existingSrc = plc.ExternalSourceGroup.ExternalSources.Find(sourceName);
            if (existingSrc != null) existingSrc.Delete();
            var ext = plc.ExternalSourceGroup.ExternalSources.CreateFromFile(sourceName, srcPath);

            try
            {
                ext.GenerateBlocksFromSource();
            }
            catch (Exception ex)
            {
                return new JObject
                {
                    ["ok"] = false,
                    ["error"] = "GenerateBlocksFromSource 失败: " + ex.Message,
                    ["sourceName"] = sourceName,
                    ["sourceFile"] = srcPath,
                    ["declared"] = new JArray(declared.Cast<object>().ToArray()),
                    ["blocksNowExisting"] = NamesExisting(plc, declared),
                    ["backups"] = backups
                };
            }

            return new JObject
            {
                ["ok"] = true,
                ["sourceName"] = sourceName,
                ["sourceFile"] = srcPath,
                ["declared"] = new JArray(declared.Cast<object>().ToArray()),
                ["blocksNowExisting"] = NamesExisting(plc, declared),
                ["backups"] = backups,
                ["note"] = "块已生成，请调用 tia_compile 检查编译错误"
            };
        }

        private string BackupBlock(Session s, PlcBlock b)
        {
            string dir = Path.Combine(_sandboxRoot, s.Id, "backups");
            Directory.CreateDirectory(dir);
            string safe = b.Name;
            foreach (char c in Path.GetInvalidFileNameChars()) safe = safe.Replace(c, '_');
            string path = Path.Combine(dir, safe + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".xml");
            b.Export(new FileInfo(path), ExportOptions.WithDefaults);
            Program.Log("backup block " + b.Name + " -> " + path);
            return path;
        }

        private static JArray NamesExisting(PlcSoftware plc, List<string> names)
        {
            var arr = new JArray();
            foreach (var n in names)
            {
                var b = FindBlock(plc.BlockGroup, n);
                if (b == null) continue;
                arr.Add(new JObject
                {
                    ["name"] = b.Name,
                    ["number"] = b.Number.ToString(),
                    ["language"] = b.ProgrammingLanguage.ToString()
                });
            }
            return arr;
        }

        // ---------------------------------------------------------------- compile

        private static int StateRank(CompilerResultState st)
        {
            switch (st.ToString())
            {
                case "Error": return 3;
                case "Warning": return 2;
                case "Information": return 1;
                default: return 0;
            }
        }

        private JObject Compile(JObject p)
        {
            var s = GetSession(p);
            string blockName = (string)p["blockName"];
            var results = new List<KeyValuePair<string, CompilerResult>>();

            if (!string.IsNullOrWhiteSpace(blockName))
            {
                var plc = ResolvePlc(s, p);
                var block = FindBlock(plc.BlockGroup, blockName);
                if (block == null) throw new InvalidOperationException("找不到块: " + blockName);
                // 块级编译服务挂在块自身上；拿不到再退到块组
                var cp = TryGetCompilable(block) ?? TryGetCompilable(plc.BlockGroup);
                if (cp == null) throw new InvalidOperationException("该块不支持编译服务: " + blockName);
                results.Add(new KeyValuePair<string, CompilerResult>(block.Name, cp.Compile()));
            }
            else
            {
                var plcs = GetPlcs(s);
                if (plcs.Count == 0) throw new InvalidOperationException("项目中没有找到 PLC，无法编译");
                foreach (var plc in plcs)
                {
                    var cp = TryGetCompilable(plc) ?? TryGetCompilable(plc.BlockGroup);
                    if (cp != null)
                    {
                        results.Add(new KeyValuePair<string, CompilerResult>(plc.Name, cp.Compile()));
                    }
                    else
                    {
                        // 兜底：逐块编译聚合
                        foreach (var b in AllBlocks(plc.BlockGroup))
                        {
                            var bcp = TryGetCompilable(b);
                            if (bcp == null) continue;
                            results.Add(new KeyValuePair<string, CompilerResult>(b.Name, bcp.Compile()));
                        }
                    }
                }
            }

            int err = 0, warn = 0, worst = 0;
            var msgs = new JArray();
            var targets = new JArray();
            foreach (var kv in results)
            {
                targets.Add(kv.Key);
                err += kv.Value.ErrorCount;
                warn += kv.Value.WarningCount;
                int rank = StateRank(kv.Value.State);
                if (rank > worst) worst = rank;
                foreach (CompilerResultMessage m in kv.Value.Messages) AppendMessage(m, msgs);
            }

            string overall = worst == 3 ? "Error" : worst == 2 ? "Warning" : worst == 1 ? "Information" : "Success";
            return new JObject
            {
                ["targets"] = targets,
                ["state"] = overall,
                ["errorCount"] = err,
                ["warningCount"] = warn,
                ["messages"] = msgs
            };
        }

        private static ICompilable TryGetCompilable(IEngineeringServiceProvider item)
        {
            try
            {
                // ICompilable 继承自 IEngineeringService，可直接作为服务类型查询。
                // 官方示例：ICompilable c = plcSoftware.GetService<ICompilable>();
                return item.GetService<ICompilable>();
            }
            catch { return null; }
        }

        private static IEnumerable<PlcBlock> AllBlocks(PlcBlockGroup group)
        {
            foreach (PlcBlock b in group.Blocks) yield return b;
            foreach (PlcBlockGroup g in group.Groups)
                foreach (var b in AllBlocks(g)) yield return b;
        }

        private static void AppendMessage(CompilerResultMessage m, JArray acc)
        {
            acc.Add(new JObject
            {
                ["state"] = m.State.ToString(),
                ["path"] = m.Path,
                ["description"] = m.Description,
                ["errorCount"] = m.ErrorCount,
                ["warningCount"] = m.WarningCount
            });
            foreach (CompilerResultMessage c in m.Messages) AppendMessage(c, acc);
        }

        // ---------------------------------------------------------------- helpers / dispose

        private static string NewSessionId()
        {
            return Guid.NewGuid().ToString("N").Substring(0, 8);
        }

        private static void CopyDirectory(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (var f in Directory.GetFiles(src))
                File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), true);
            foreach (var d in Directory.GetDirectories(src))
                CopyDirectory(d, Path.Combine(dst, Path.GetFileName(d)));
        }

        public void Dispose()
        {
            foreach (var s in _sessions.Values.ToList())
            {
                try { s.Project.Close(); } catch (Exception ex) { Program.Log("close failed: " + ex.Message); }
            }
            _sessions.Clear();
            if (_tia != null)
            {
                try { _tia.Dispose(); } catch (Exception ex) { Program.Log("tia dispose failed: " + ex.Message); }
                _tia = null;
            }
        }
    }
}