using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

// MockWorker：与 TiaMcp.Worker 完全相同的 stdio JSON-RPC 协议，用内存假项目状态实现，
// 用于在没装 TIA 的机器上（或单元测试里）验证 MCP Server 全链路。

var host = new MockHost();
var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
var writeLock = new object();

void WriteResponse(JsonNode? id, JsonObject result)
{
    var resp = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };
    lock (writeLock) stdout.WriteLine(resp.ToJsonString());
}
void WriteError(JsonNode? id, int code, string message)
{
    var resp = new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };
    lock (writeLock) stdout.WriteLine(resp.ToJsonString());
}

Console.Error.WriteLine("[mock-worker] started");
string? line;
while ((line = await stdin.ReadLineAsync()) is not null)
{
    if (string.IsNullOrWhiteSpace(line)) continue;
    JsonNode? req;
    try { req = JsonNode.Parse(line); } catch { continue; }
    var id = req?["id"];
    var method = req?["method"]?.GetValue<string>();
    if (method == "shutdown")
    {
        WriteResponse(id, new JsonObject { ["ok"] = true });
        break;
    }
    try
    {
        var p = req?["params"] as JsonObject ?? new JsonObject();
        var result = host.Handle(method ?? "", p);
        WriteResponse(id, result);
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine("[mock-worker] ERROR " + method + ": " + ex.Message);
        WriteError(id, -32000, ex.GetType().Name + ": " + ex.Message);
    }
}
Console.Error.WriteLine("[mock-worker] exit");

sealed class MockBlock
{
    public required string Name { get; set; }
    public required string Number { get; set; }
    public string Language { get; set; } = "SCL";
    public string Group { get; set; } = "";
    public bool HasSyntaxError { get; set; }
}

sealed class MockSession
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string ProjectPath { get; init; }
    public string? SourcePath { get; init; }
    public List<MockBlock> Blocks { get; } = new()
    {
        new MockBlock { Name = "Main", Number = "1", Language = "LAD" }
    };
    public List<string> Backups { get; } = new();
    public List<(string Name, string Type, string Addr)> Tags { get; } = new()
    {
        ("Start", "Bool", "%I0.0"),
        ("Stop", "Bool", "%I0.1"),
        ("Run", "Bool", "%Q0.0")
    };
}

sealed class MockHost
{
    private readonly Dictionary<string, MockSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex BlockDecl = new(
        @"(?im)^\s*(FUNCTION_BLOCK|FUNCTION|ORGANIZATION_BLOCK|DATA_BLOCK|TYPE)\s+""?([A-Za-z_][A-Za-z0-9_.]*)""?",
        RegexOptions.Compiled);

    public JsonObject Handle(string method, JsonObject p)
    {
        return method switch
        {
            "env_check" => EnvCheck(),
            "session_list" => SessionList(),
            "project_create" => ProjectCreate(p),
            "project_open" => ProjectOpen(p),
            "project_info" => ProjectInfo(p),
            "list_blocks" => ListBlocks(p),
            "list_tags" => ListTags(p),
            "list_types" => ListTypes(p),
            "create_tags" => CreateTags(p),
            "export_block" => ExportBlock(p),
            "generate_from_scl" => GenerateFromScl(p),
            "compile" => Compile(p),
            "project_save" => ProjectSave(p),
            "project_close" => ProjectClose(p),
            _ => throw new InvalidOperationException("unknown method: " + method)
        };
    }

    private static string Str(JsonObject p, string key) => p[key]?.GetValue<string>() ?? "";
    private static bool Bool(JsonObject p, string key, bool def = false)
        => p[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : def;

    private static JsonObject EnvCheck() => new()
    {
        ["ok"] = true,
        ["mock"] = true,
        ["tiaVersion"] = "V20 (mock)",
        ["message"] = "MockWorker 运行中（未连接真实 TIA）"
    };

    private JsonObject SessionList()
    {
        var arr = new JsonArray();
        foreach (var s in _sessions.Values)
            arr.Add(new JsonObject { ["sessionId"] = s.Id, ["name"] = s.Name, ["projectPath"] = s.ProjectPath });
        return new JsonObject { ["count"] = arr.Count, ["sessions"] = arr };
    }

    private MockSession GetSession(JsonObject p)
    {
        var id = Str(p, "sessionId");
        if (!_sessions.TryGetValue(id, out var s)) throw new InvalidOperationException("unknown or missing sessionId: " + id);
        return s;
    }

    private JsonObject ProjectCreate(JsonObject p)
    {
        var name = Str(p, "name");
        var dir = Str(p, "directory");
        if (name.Length == 0) throw new ArgumentException("name is required");
        if (dir.Length == 0) throw new ArgumentException("directory is required");
        var sid = Guid.NewGuid().ToString("N")[..8];
        var path = Path.Combine(dir, name, name + ".ap20");
        _sessions[sid] = new MockSession { Id = sid, Name = name, ProjectPath = path };
        return new JsonObject
        {
            ["ok"] = true,
            ["sessionId"] = sid,
            ["name"] = name,
            ["projectPath"] = path,
            ["version"] = "V20 (mock)"
        };
    }

    private JsonObject ProjectOpen(JsonObject p)
    {
        var path = Str(p, "path");
        if (path.Length == 0) throw new ArgumentException("path is required");
        var sid = Guid.NewGuid().ToString("N")[..8];
        var name = Path.GetFileNameWithoutExtension(path.TrimEnd('\\', '/'));
        _sessions[sid] = new MockSession { Id = sid, Name = name, ProjectPath = path + " (sandbox copy)", SourcePath = path };
        return new JsonObject
        {
            ["ok"] = true,
            ["sessionId"] = sid,
            ["name"] = name,
            ["sourcePath"] = path,
            ["projectPath"] = path + " (sandbox copy)",
            ["note"] = "mock: 模拟沙箱副本"
        };
    }

    private JsonObject ProjectInfo(JsonObject p)
    {
        var s = GetSession(p);
        return new JsonObject
        {
            ["sessionId"] = s.Id,
            ["name"] = s.Name,
            ["path"] = s.ProjectPath,
            ["version"] = "V20 (mock)",
            ["sourcePath"] = s.SourcePath,
            ["devices"] = new JsonArray(new JsonObject
            {
                ["name"] = "PLC_1",
                ["hasPlc"] = true,
                ["plc"] = "PLC_1",
                ["blockCount"] = s.Blocks.Count
            }),
            ["tiaInstanceRunning"] = true
        };
    }

    private JsonObject ListBlocks(JsonObject p)
    {
        var s = GetSession(p);
        var arr = new JsonArray();
        foreach (var b in s.Blocks)
            arr.Add(new JsonObject { ["name"] = b.Name, ["number"] = b.Number, ["language"] = b.Language, ["group"] = b.Group });
        return new JsonObject { ["plc"] = "PLC_1", ["count"] = arr.Count, ["blocks"] = arr };
    }

    private JsonObject ListTags(JsonObject p)
    {
        var s = GetSession(p);
        var tags = new JsonArray();
        foreach (var t in s.Tags)
            tags.Add(new JsonObject { ["name"] = t.Name, ["type"] = t.Type, ["address"] = t.Addr });
        var tables = new JsonArray(new JsonObject
        {
            ["name"] = "Default tag table",
            ["group"] = "",
            ["tagCount"] = tags.Count,
            ["tags"] = tags
        });
        return new JsonObject { ["plc"] = "PLC_1", ["tableCount"] = 1, ["tagCount"] = tags.Count, ["tables"] = tables };
    }

    private JsonObject CreateTags(JsonObject p)
    {
        var s = GetSession(p);
        var table = Str(p, "table");
        if (table.Length == 0) table = "AI_Tags";
        var arr = p["tags"] as JsonArray ?? throw new ArgumentException("tags is required (array of {name, type, address})");
        if (arr.Count == 0) throw new ArgumentException("tags is required (array of {name, type, address})");
        var created = new JsonArray();
        var existing = new JsonArray();
        foreach (var item in arr)
        {
            var o = item as JsonObject ?? throw new ArgumentException("each tag must be an object {name, type, address}");
            var name = o["name"]?.GetValue<string>() ?? "";
            var type = o["type"]?.GetValue<string>() ?? "";
            var addr = o["address"]?.GetValue<string>() ?? "";
            if (name.Length == 0 || type.Length == 0 || addr.Length == 0)
                throw new ArgumentException("each tag needs name, type, address");
            if (s.Tags.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                existing.Add(name);
                continue;
            }
            s.Tags.Add((name, type, addr));
            created.Add(new JsonObject { ["name"] = name, ["type"] = type, ["address"] = addr });
        }
        return new JsonObject
        {
            ["ok"] = true,
            ["plc"] = "PLC_1",
            ["table"] = table,
            ["tableCreated"] = true,
            ["created"] = created,
            ["existing"] = existing
        };
    }

    private JsonObject ListTypes(JsonObject p)
    {
        var s = GetSession(p);
        var types = new JsonArray(new JsonObject
        {
            ["name"] = "UDT_Motor",
            ["namespace"] = "",
            ["group"] = ""
        });
        return new JsonObject { ["plc"] = "PLC_1", ["count"] = types.Count, ["types"] = types };
    }

    private JsonObject ExportBlock(JsonObject p)
    {
        var s = GetSession(p);
        var name = Str(p, "blockName");
        var b = s.Blocks.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException("找不到块: " + name);
        return new JsonObject
        {
            ["name"] = b.Name,
            ["number"] = b.Number,
            ["language"] = b.Language,
            ["xml"] = $"<Document><SW.Blocks.Block><AttributeList><Name>{b.Name}</Name><Number>{b.Number}</Number></AttributeList></SW.Blocks.Block></Document>"
        };
    }

    private JsonObject GenerateFromScl(JsonObject p)
    {
        var s = GetSession(p);
        var scl = Str(p, "scl");
        if (scl.Length == 0) throw new ArgumentException("scl is required");
        var overwrite = Bool(p, "overwrite");
        var sourceName = Str(p, "sourceName");
        if (sourceName.Length == 0) sourceName = "AI_Source_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");

        var declared = new List<(string Keyword, string Name)>();
        foreach (Match m in BlockDecl.Matches(scl))
        {
            var kw = m.Groups[1].Value;
            var n = m.Groups[2].Value;
            if (!declared.Any(d => string.Equals(d.Name, n, StringComparison.OrdinalIgnoreCase)))
                declared.Add((kw, n));
        }

        var conflicts = declared.Where(d => s.Blocks.Any(b => string.Equals(b.Name, d.Name, StringComparison.OrdinalIgnoreCase)))
                                .Select(d => d.Name).ToList();
        if (conflicts.Count > 0 && !overwrite)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "以下块已存在，拒绝覆盖（确认后可传 overwrite=true）",
                ["conflicts"] = ToArray(conflicts)
            };
        }
        var backups = new JsonArray();
        if (overwrite)
        {
            foreach (var c in conflicts)
            {
                var bp = "mock://backups/" + c + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".xml";
                s.Backups.Add(bp);
                backups.Add(new JsonObject { ["name"] = c, ["backupPath"] = bp });
            }
            s.Blocks.RemoveAll(b => conflicts.Any(c => string.Equals(c, b.Name, StringComparison.OrdinalIgnoreCase)));
        }

        bool syntaxError = scl.Contains("SYNTAX_ERROR", StringComparison.OrdinalIgnoreCase);
        foreach (var (kw, n) in declared)
        {
            var lang = kw switch
            {
                "FUNCTION_BLOCK" => "FB",
                "FUNCTION" => "FC",
                "ORGANIZATION_BLOCK" => "OB",
                "DATA_BLOCK" => "DB",
                _ => "UDT"
            };
            if (lang == "UDT") continue;
            s.Blocks.Add(new MockBlock { Name = n, Number = (100 + s.Blocks.Count).ToString(), Language = "SCL", HasSyntaxError = syntaxError });
        }

        var declaredArr = new JsonArray();
        foreach (var d in declared) declaredArr.Add(d.Name);
        return new JsonObject
        {
            ["ok"] = true,
            ["sourceName"] = sourceName,
            ["sourceFile"] = "mock://" + sourceName + ".scl",
            ["declared"] = declaredArr.DeepClone(),
            ["blocksNowExisting"] = ExistingBlocks(s, declared.Select(d => d.Name)),
            ["backups"] = backups,
            ["note"] = "mock: 块已生成，请调用 tia_compile 检查编译错误"
        };
    }

    private JsonObject Compile(JsonObject p)
    {
        var s = GetSession(p);
        var blockName = Str(p, "blockName");
        var targets = new List<MockBlock>();
        if (blockName.Length > 0)
        {
            var b = s.Blocks.FirstOrDefault(x => string.Equals(x.Name, blockName, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException("找不到块: " + blockName);
            targets.Add(b);
        }
        else targets.AddRange(s.Blocks);

        var msgs = new JsonArray();
        int err = 0;
        foreach (var b in targets.Where(x => x.HasSyntaxError))
        {
            err++;
            msgs.Add(new JsonObject
            {
                ["state"] = "Error",
                ["path"] = "PLC_1/程序块/" + b.Name,
                ["description"] = "Mock 编译错误：SYNTAX_ERROR 标记触发（模拟未定义标识符/语法错误）",
                ["errorCount"] = 1,
                ["warningCount"] = 0
            });
        }
        return new JsonObject
        {
            ["targets"] = ToArray(blockName.Length > 0 ? new List<string> { blockName } : new List<string> { "PLC_1" }),
            ["state"] = err > 0 ? "Error" : "Success",
            ["errorCount"] = err,
            ["warningCount"] = 0,
            ["messages"] = msgs
        };
    }

    private JsonObject ProjectSave(JsonObject p)
    {
        var s = GetSession(p);
        return new JsonObject { ["ok"] = true, ["projectPath"] = s.ProjectPath };
    }

    private JsonObject ProjectClose(JsonObject p)
    {
        var s = GetSession(p);
        _sessions.Remove(s.Id);
        return new JsonObject { ["ok"] = true, ["projectPath"] = s.ProjectPath, ["sandboxDir"] = Path.GetDirectoryName(s.ProjectPath) };
    }

    private static JsonArray ExistingBlocks(MockSession s, IEnumerable<string> names)
    {
        var arr = new JsonArray();
        foreach (var n in names)
        {
            var b = s.Blocks.FirstOrDefault(x => string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase));
            if (b != null)
                arr.Add(new JsonObject { ["name"] = b.Name, ["number"] = b.Number, ["language"] = b.Language });
        }
        return arr;
    }

    private static JsonArray ToArray(IEnumerable<string> items)
    {
        var arr = new JsonArray();
        foreach (var i in items) arr.Add(i);
        return arr;
    }
}