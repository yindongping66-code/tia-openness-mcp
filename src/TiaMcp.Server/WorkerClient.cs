using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TiaMcp.Server;

/// <summary>
/// 管理 Worker 子进程（真实 Openness Worker 或 MockWorker），逐行 JSON-RPC 2.0 通信。
///
/// v0.2 语义：
/// - 发现：显式 TIA_MCP_WORKER 优先；默认只找真实 Worker（.exe 与无扩展名 apphost），
///   绝不静默回退 Mock——除非 TIA_MCP_ALLOW_MOCK=1，或显式指向 mock 命名的可执行文件。
/// - 启动握手：protocolVersion/mode/mock/TIA 版本/domains/policy；协议不符或
///   mock 未获允许时拒绝使用该 Worker（结构化错误，Server 不崩溃）。
/// - 串行 + 有界队列：同一时间一个在途调用，等待者上限 TIA_MCP_MAX_QUEUE，超出立即重试型错误。
/// - 发送前取消/截止：不执行；发送后超时/取消：outcomeUnknown（写操作），并毒化后续写，
///   直到迟到响应到达或 Worker 重启。绝不把未知结果伪装成已回滚。
/// - Worker 崩溃：后续调用自动重启并重新握手；旧会话明确报告丢失，不伪造连续性。
/// - 所有工具结果都是结构化 JSON 信封字符串，保留 v0.1 顶层字段兼容。
/// </summary>
public sealed class WorkerClient : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly string[] RealNames = { "TiaMcp.Worker.exe", "TiaMcp.Worker" };
    private static readonly string[] MockNames = { "TiaMcp.MockWorker.exe", "TiaMcp.MockWorker" };
    private static readonly string[] ReservedEnvelopeKeys =
    {
        "ok", "operationId", "mode", "mock", "risk", "warnings", "result", "error",
        "serverVersion", "protocolVersion", "workerGeneration"
    };

    public ServerPolicy Policy { get; }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _inSystem;
    private long _nextId;
    private bool _disposed;

    private readonly object _stateLock = new();
    private Process? _proc;
    private StreamWriter? _stdin;
    private int _generation;
    private bool _workerDead = true;
    private string _mode = "unknown"; // real | mock | unknown
    private bool _mock;
    private JsonObject? _handshake;
    private string? _workerPath;
    private bool _explicitWorker;
    private string? _lastWorkerError;

    private readonly ConcurrentDictionary<long, Pending> _pending = new();
    private long? _poisonedId;
    private string? _poisonedMethod;
    private string? _poisonedOperationId;

    private readonly HashSet<string> _knownSessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _lostSessions = new(StringComparer.OrdinalIgnoreCase);

    // 计划风险缓存放在单例 WorkerClient 上（工具类实例可能按调用创建，不能依赖其字段）。
    private readonly ConcurrentDictionary<string, (string Risk, DateTimeOffset Expires)> _planRisks = new();

    public void RememberPlanRisk(string planId, string risk)
    {
        if (_planRisks.Count > 512)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var kv in _planRisks.Where(kv => kv.Value.Expires < now).ToList())
                _planRisks.TryRemove(kv.Key, out _);
        }
        _planRisks[planId] = (risk, DateTimeOffset.UtcNow.AddSeconds(Policy.PlanTtlSec));
    }

    public string? KnownPlanRisk(string? planId)
    {
        if (string.IsNullOrWhiteSpace(planId)) return null;
        return _planRisks.TryGetValue(planId.Trim(), out var entry)
               && entry.Expires > DateTimeOffset.UtcNow
            ? entry.Risk
            : null;
    }

    private sealed class Pending
    {
        public required TaskCompletionSource<JsonNode?> Tcs { get; init; }
        public required string Method { get; init; }
        public required bool ReadOnly { get; init; }
        public required string OperationId { get; init; }
    }

    private sealed record CoreResult(JsonNode? Result, List<string> Warnings);

    public WorkerClient(bool remoteMode = false)
    {
        // 构造不启动 Worker、不抛错：发现/握手失败以结构化信封呈现，Server 保持可用。
        // remoteMode=true（HTTP 传输）时策略强制关闭在线/下载/强制，环境变量不能放宽。
        Policy = ServerPolicy.FromEnvironment(remoteMode);
    }

    // ---------- 对外执行入口 ----------

    /// <summary>执行一次 Worker 调用，永远返回 JSON 信封字符串（不抛业务异常）。</summary>
    public async Task<string> ExecuteAsync(WorkerCall call, CancellationToken ct = default)
    {
        try
        {
            var core = await ExecuteCoreAsync(call, ct);
            return SuccessEnvelope(call.Risk, call.OperationId, core.Result, core.Warnings);
        }
        catch (TiaErrorException ex)
        {
            return ErrorEnvelope(call.Risk, call.OperationId, ex);
        }
        catch (Exception ex)
        {
            return ErrorEnvelope(call.Risk, call.OperationId,
                new TiaErrorException("INTERNAL_ERROR", "Server 内部错误：" + ex.Message));
        }
    }

    /// <summary>确保 Worker 已启动并完成握手（资源读取用）。失败返回结构化错误，不抛。</summary>
    public async Task<(bool Ok, TiaErrorException? Error, List<string> Warnings)> EnsureStartedAsync(
        CancellationToken ct = default)
    {
        try
        {
            var core = await ExecuteCoreAsync(null, ct);
            return (true, null, core.Warnings);
        }
        catch (TiaErrorException ex)
        {
            return (false, ex, new List<string>());
        }
        catch (Exception ex)
        {
            return (false, new TiaErrorException("INTERNAL_ERROR", ex.Message), new List<string>());
        }
    }

    /// <summary>capabilities 文档（工具结果与 tia://capabilities 资源共用）。</summary>
    public async Task<(JsonObject Document, TiaErrorException? Error, List<string> Warnings)>
        CapabilitiesDocumentAsync(CancellationToken ct = default)
    {
        var call = new WorkerCall("capabilities", new JsonObject(), "R0", true,
            TiaContract.NewOperationId());
        try
        {
            var core = await ExecuteCoreAsync(call, ct);
            return (BuildCapabilitiesDocument(core.Result, null), null, core.Warnings);
        }
        catch (TiaErrorException ex)
        {
            // Worker 不可用时仍给出 Server 侧能力/策略文档，并显式标注错误与 mode。
            return (BuildCapabilitiesDocument(null, ex), ex, new List<string>());
        }
        catch (Exception ex)
        {
            var err = new TiaErrorException("INTERNAL_ERROR", ex.Message);
            return (BuildCapabilitiesDocument(null, err), err, new List<string>());
        }
    }

    public (string Mode, bool Mock, int Generation, bool Running) Snapshot()
    {
        lock (_stateLock)
            return (_mode, _mock, _generation, _proc is { HasExited: false } && !_workerDead);
    }

    // ---------- 核心：队列、截止、毒化、重启 ----------

    private async Task<CoreResult> ExecuteCoreAsync(WorkerCall? call, CancellationToken ct)
    {
        if (_disposed)
            throw TiaErrorException.WorkerUnavailable("Server 正在关闭，Worker 不可用。", retryable: false);

        var timeout = TimeSpan.FromSeconds(Policy.TimeoutSec);
        var deadline = DateTimeOffset.UtcNow + timeout;
        var warnings = new List<string>();

        // 有界队列：1 个在途 + MaxQueue 个等待者，超出立即返回可重试错误。
        if (Interlocked.Increment(ref _inSystem) > 1 + Policy.MaxQueue)
        {
            Interlocked.Decrement(ref _inSystem);
            throw new TiaErrorException("QUEUE_FULL",
                $"Worker 调用队列已满（在途 1 + 等待上限 {Policy.MaxQueue}），请稍后重试。",
                retryable: true,
                details: new JsonObject { ["maxQueue"] = Policy.MaxQueue });
        }

        var gateAcquired = false;
        try
        {
            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // 排队等待有独立上限（TIA_MCP_QUEUE_TIMEOUT_SEC，未配置时等于总超时）；
            // 客户端断开只取消排队等待，不影响已在途的 Worker 调用。
            waitCts.CancelAfter(TimeSpan.FromSeconds(Policy.QueueTimeoutSec));
            try
            {
                await _gate.WaitAsync(waitCts.Token);
                gateAcquired = true;
            }
            catch (OperationCanceledException)
            {
                // 发送前取消/截止：请求从未发出，确定未执行。
                if (ct.IsCancellationRequested)
                    throw new TiaErrorException("CANCELLED",
                        "调用在发送给 Worker 前被取消，未执行。", retryable: true);
                throw new TiaErrorException("QUEUE_TIMEOUT",
                    $"排队等待超过 {Policy.QueueTimeoutSec} 秒（TIA_MCP_QUEUE_TIMEOUT_SEC），未发送、未执行。",
                    retryable: true,
                    details: new JsonObject { ["queueTimeoutSec"] = Policy.QueueTimeoutSec });
            }

            if (ct.IsCancellationRequested)
                throw new TiaErrorException("CANCELLED", "调用在发送给 Worker 前被取消，未执行。",
                    retryable: true);
            if (DateTimeOffset.UtcNow >= deadline)
                throw new TiaErrorException("DEADLINE_EXCEEDED",
                    "截止时间已过，未发送、未执行。", retryable: true);

            // 只读策略纵深防御（工具层已按语义检查；此处兜底）。
            // project_open 只操作沙箱副本、operation_plan 不改工程，豁免。
            if (call is not null && Policy.ReadOnly && !call.ReadOnly
                && call.Method is not ("project_open" or "operation_plan"))
                Policy.CheckWritable(call.Method, call.Risk);

            // 丢失会话明确报告，不伪造连续性。
            if (call is not null
                && JsonRead.GetString(call.Params, "sessionId") is { } sid
                && IsLostSession(sid))
                throw new TiaErrorException("NOT_FOUND",
                    $"会话 {sid} 已因 Worker 重启丢失，无法恢复；请重新 project_create/project_open。",
                    details: new JsonObject
                    {
                        ["sessionId"] = sid,
                        ["lostDueToWorkerRestart"] = true
                    });

            warnings.AddRange(await EnsureWorkerAsync(deadline, ct));

            if (call is null)
                return new CoreResult(SnapshotHandshake(), warnings);

            // 毒化检查：上一次发送后超时/取消的写结果未知，迟到响应或重启前拒绝后续写。
            lock (_stateLock)
            {
                if (_poisonedId is not null && !call.ReadOnly)
                    throw TiaErrorException.WorkerUnavailable(
                        $"上一次调用 {_poisonedMethod}（{_poisonedOperationId}）发送后超时/取消，结果未知；" +
                        "在迟到响应到达或 Worker 重启前拒绝后续写操作，以免在未知状态上叠加修改。",
                        retryable: true, outcomeUnknown: true,
                        details: new JsonObject
                        {
                            ["poisonedMethod"] = _poisonedMethod,
                            ["poisonedOperationId"] = _poisonedOperationId
                        });
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new TiaErrorException("DEADLINE_EXCEEDED",
                    "截止时间已过，未发送、未执行。", retryable: true);

            var result = await SendAndWaitAsync(call, deadline, remaining, ct);
            TrackSessions(call, result);
            return new CoreResult(result, warnings);
        }
        finally
        {
            if (gateAcquired) _gate.Release();
            Interlocked.Decrement(ref _inSystem);
        }
    }

    private async Task<JsonNode?> SendAndWaitAsync(
        WorkerCall call, DateTimeOffset deadline, TimeSpan remaining, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var pending = new Pending
        {
            Tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously),
            Method = call.Method,
            ReadOnly = call.ReadOnly,
            OperationId = call.OperationId
        };

        var parameters = (JsonObject)call.Params.DeepClone();
        parameters["_meta"] = new JsonObject
        {
            ["operationId"] = call.OperationId,
            ["idempotencyKey"] = call.IdempotencyKey ?? call.OperationId,
            ["deadlineUnixMs"] = deadline.ToUnixTimeMilliseconds(),
            ["risk"] = call.Risk,
            ["readOnly"] = call.ReadOnly,
            ["tool"] = call.Method,
            ["clientVersion"] = TiaContract.ProductVersion,
            ["workerGeneration"] = Snapshot().Generation
        };

        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = call.Method,
            ["params"] = parameters
        };
        var line = request.ToJsonString();
        var bytes = Encoding.UTF8.GetByteCount(line);
        if (bytes > Policy.MaxRequestBytes)
            throw new TiaErrorException("PAYLOAD_TOO_LARGE",
                $"请求载荷 {bytes} 字节超过上限 {Policy.MaxRequestBytes} 字节，未发送。",
                details: new JsonObject { ["bytes"] = bytes, ["maxBytes"] = Policy.MaxRequestBytes });

        _pending[id] = pending;
        StreamWriter stdin;
        lock (_stateLock)
        {
            if (_stdin is null || _workerDead)
            {
                _pending.TryRemove(id, out _);
                throw TiaErrorException.WorkerUnavailable("Worker 不可用（未启动或已退出），未发送。");
            }
            stdin = _stdin;
        }

        try
        {
            await stdin.WriteLineAsync(line.AsMemory(), ct);
            await stdin.FlushAsync(ct);
        }
        catch (OperationCanceledException)
        {
            // 写出阶段被取消：无法确定 Worker 是否已收到整行，按发送后未知处理（写操作）。
            Poison(id, call);
            throw new TiaErrorException("CANCELLED",
                call.ReadOnly
                    ? "调用在发送过程中被取消（只读操作，无工程修改）。"
                    : "调用在发送过程中被取消，Worker 是否已执行未知；后续写已被毒化直至迟到响应或重启。",
                retryable: false, outcomeUnknown: !call.ReadOnly);
        }
        catch (Exception ex)
        {
            _pending.TryRemove(id, out _);
            MarkWorkerDead();
            throw TiaErrorException.WorkerUnavailable(
                "向 Worker 发送请求失败，Worker 可能已崩溃；下一次调用将尝试重启。原因：" + ex.Message,
                outcomeUnknown: !call.ReadOnly);
        }

        try
        {
            var result = await pending.Tcs.Task.WaitAsync(remaining, ct);
            return UnwrapResult(call, result);
        }
        catch (TimeoutException)
        {
            // 保留 pending：迟到响应到达时清毒。结果未知，绝不伪装失败已回滚。
            Poison(id, call);
            throw new TiaErrorException(
                call.ReadOnly ? "TIMEOUT" : "TIMEOUT_UNKNOWN",
                call.ReadOnly
                    ? $"{call.Method} 在 {Policy.TimeoutSec} 秒内未返回（只读操作，无工程修改）。"
                    : $"{call.Method} 在 {Policy.TimeoutSec} 秒内未返回，是否已执行未知；" +
                      "后续写已被毒化直至迟到响应或 Worker 重启。可调大 TIA_MCP_TIMEOUT_SEC。",
                retryable: false, outcomeUnknown: !call.ReadOnly,
                details: new JsonObject { ["method"] = call.Method, ["timeoutSec"] = Policy.TimeoutSec });
        }
        catch (OperationCanceledException)
        {
            Poison(id, call);
            throw new TiaErrorException("CANCELLED",
                call.ReadOnly
                    ? "调用发送后被取消（只读操作，无工程修改）。"
                    : "调用发送后被取消，Worker 是否已执行未知；后续写已被毒化直至迟到响应或重启。",
                retryable: false, outcomeUnknown: !call.ReadOnly);
        }
    }

    /// <summary>Worker 以 result.ok=false + result.error 报告失败时，转成结构化错误（保留部分结果）。</summary>
    private static JsonNode? UnwrapResult(WorkerCall call, JsonNode? result)
    {
        if (result is JsonObject obj
            && JsonRead.GetBool(obj, "ok") == false
            && obj["error"] is JsonObject err)
        {
            var ex = ParseStructuredError(err, call.ReadOnly);
            ex.PartialResult = result.DeepClone();
            throw ex;
        }
        return result;
    }

    private static TiaErrorException ParseStructuredError(JsonObject err, bool readOnly)
    {
        var code = JsonRead.GetString(err, "code") ?? "INTERNAL_ERROR";
        var message = JsonRead.GetString(err, "message") ?? "Worker 返回错误";
        var retryable = JsonRead.GetBool(err, "retryable") ?? false;
        var outcomeUnknown = JsonRead.GetBool(err, "outcomeUnknown") ?? false;
        var details = err["details"] as JsonObject ?? new JsonObject();
        return new TiaErrorException(code, message, retryable,
            outcomeUnknown && !readOnly, (JsonObject)details.DeepClone());
    }

    private void Poison(long id, WorkerCall call)
    {
        lock (_stateLock)
        {
            _poisonedId = id;
            _poisonedMethod = call.Method;
            _poisonedOperationId = call.OperationId;
        }
    }

    // ---------- Worker 发现、启动、握手、重启 ----------

    private (string Path, bool Explicit, bool MockNamed) DiscoverWorker()
    {
        var explicitPath = Environment.GetEnvironmentVariable("TIA_MCP_WORKER");
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var p = explicitPath.Trim();
            if (!File.Exists(p))
                throw TiaErrorException.WorkerUnavailable(
                    $"TIA_MCP_WORKER 指向的文件不存在：{p}", retryable: false);
            var full = Path.GetFullPath(p);
            var mockNamed = Path.GetFileName(full).Contains("mock", StringComparison.OrdinalIgnoreCase);
            return (full, true, mockNamed);
        }

        var baseDir = AppContext.BaseDirectory;
        foreach (var name in RealNames)
        {
            var candidate = Path.Combine(baseDir, name);
            if (File.Exists(candidate)) return (candidate, false, false);
        }

        var mockFound = MockNames
            .Select(n => Path.Combine(baseDir, n))
            .FirstOrDefault(File.Exists);
        if (mockFound is not null)
        {
            if (Policy.AllowMock) return (mockFound, false, true);
            throw TiaErrorException.PolicyDenied(
                "同目录只有 MockWorker，Server 不会静默回退到 Mock。" +
                "如需 mock 联调，请设置 TIA_MCP_ALLOW_MOCK=1，或用 TIA_MCP_WORKER 显式指向 MockWorker；" +
                "真实运行请放置 TiaMcp.Worker(.exe) 或用 TIA_MCP_WORKER 指向真实 Worker。",
                new JsonObject { ["mockWorkerFound"] = mockFound, ["allowMock"] = false });
        }

        throw TiaErrorException.WorkerUnavailable(
            $"找不到 Worker 可执行文件（在 {baseDir} 查找 {string.Join("、", RealNames)}）。" +
            "请用 TIA_MCP_WORKER 指向真实 Worker，或在允许 mock 时指向 MockWorker。",
            retryable: false,
            details: new JsonObject { ["searchedDirectory"] = baseDir });
    }

    /// <summary>确保 Worker 运行且握手通过；崩溃后重启并报告丢失会话。调用方持有 _gate。</summary>
    private async Task<List<string>> EnsureWorkerAsync(DateTimeOffset deadline, CancellationToken ct)
    {
        var warnings = new List<string>();
        lock (_stateLock)
        {
            if (_proc is { HasExited: false } && !_workerDead && _handshake is not null)
                return warnings;
        }

        // 旧 Worker 已死：其会话全部丢失，明确记录。
        List<string> lost;
        lock (_stateLock)
        {
            lost = _knownSessions.ToList();
            foreach (var s in lost) _lostSessions.Add(s);
            _knownSessions.Clear();
            _poisonedId = null;
            _poisonedMethod = null;
            _poisonedOperationId = null;
        }
        CleanupProcess();

        var (path, explicitWorker, mockNamed) = DiscoverWorker();
        var mockAllowed = Policy.AllowMock || (explicitWorker && mockNamed);

        Process proc;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false),
                WorkingDirectory = Path.GetDirectoryName(path) ?? AppContext.BaseDirectory
            };
            proc = Process.Start(psi)
                   ?? throw new InvalidOperationException("Process.Start 返回空");
        }
        catch (Exception ex)
        {
            lock (_stateLock) { _lastWorkerError = ex.Message; _mode = "unknown"; _mock = false; }
            throw TiaErrorException.WorkerUnavailable($"无法启动 Worker（{path}）：{ex.Message}");
        }

        int generation;
        lock (_stateLock)
        {
            _proc = proc;
            _stdin = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false));
            _workerDead = false;
            _handshake = null;
            _workerPath = path;
            _explicitWorker = explicitWorker;
            generation = ++_generation;
        }
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null) Console.Error.WriteLine("[worker] " + e.Data);
        };
        proc.BeginErrorReadLine();
        _ = Task.Run(() => PumpAsync(proc, generation));

        try
        {
            var handshake = await HandshakeAsync(deadline, ct);
            var mode = JsonRead.GetString(handshake, "mode")?.ToLowerInvariant();
            var mockFlag = JsonRead.GetBool(handshake, "mock") ?? false;
            var protocol = JsonRead.GetLong(handshake, "protocolVersion");
            if (JsonRead.GetBool(handshake, "ok") == false)
                throw TiaErrorException.WorkerUnavailable(
                    "Worker 握手返回 ok=false：" + (JsonRead.GetString(handshake, "message") ?? handshake.ToJsonString()));
            if (protocol != TiaContract.ProtocolVersion)
                throw new TiaErrorException("UNSUPPORTED",
                    $"Worker 协议版本不匹配：期望 {TiaContract.ProtocolVersion}，实际 {(protocol?.ToString() ?? "缺失")}。拒绝使用该 Worker。",
                    details: new JsonObject
                    {
                        ["expectedProtocolVersion"] = TiaContract.ProtocolVersion,
                        ["actualProtocolVersion"] = protocol
                    });
            if (mode is not ("real" or "mock"))
                throw new TiaErrorException("UNSUPPORTED",
                    $"Worker 握手 mode 无效（只能是 real/mock）：{mode ?? "缺失"}。拒绝使用该 Worker。");
            var isMock = mode == "mock" || mockFlag;
            if (isMock && !mockAllowed)
                throw TiaErrorException.PolicyDenied(
                    "Worker 报告 mode=mock，但 mock 未获允许（需 TIA_MCP_ALLOW_MOCK=1，" +
                    "或用 TIA_MCP_WORKER 显式指向 mock 命名的可执行文件）。拒绝静默使用 Mock。",
                    new JsonObject { ["workerPath"] = path, ["mode"] = mode });

            lock (_stateLock)
            {
                _handshake = handshake;
                _mode = isMock ? "mock" : "real";
                _mock = isMock;
                _lastWorkerError = null;
            }
            if (generation > 1)
            {
                warnings.Add($"Worker 已重启（第 {generation} 代）；重启前的会话已丢失，不做连续性伪造。");
                if (lost.Count > 0)
                    warnings.Add("丢失的会话：" + string.Join(", ", lost));
            }
            if (isMock)
                warnings.Add("MOCK Worker：所有结果均为模拟，不接触真实 TIA/PLC。");
            return warnings;
        }
        catch (Exception ex)
        {
            CleanupProcess();
            lock (_stateLock)
            {
                _mode = "unknown";
                _mock = false;
                _handshake = null;
                _lastWorkerError = ex.Message;
            }
            if (ex is TiaErrorException) throw;
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
                throw new TiaErrorException("CANCELLED", "Worker 启动/握手期间被取消，未执行任何操作。",
                    retryable: true);
            throw TiaErrorException.WorkerUnavailable("Worker 启动/握手失败：" + ex.Message);
        }
    }

    private async Task<JsonObject> HandshakeAsync(DateTimeOffset deadline, CancellationToken ct)
    {
        var id = Interlocked.Increment(ref _nextId);
        var pending = new Pending
        {
            Tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously),
            Method = "handshake",
            ReadOnly = true,
            OperationId = TiaContract.NewOperationId()
        };
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = "handshake",
            ["params"] = new JsonObject
            {
                ["protocolVersion"] = TiaContract.ProtocolVersion,
                ["client"] = new JsonObject
                {
                    ["name"] = TiaContract.ServerName,
                    ["version"] = TiaContract.ProductVersion
                },
                ["policy"] = Policy.ToJson(),
                ["_meta"] = new JsonObject
                {
                    ["operationId"] = pending.OperationId,
                    ["idempotencyKey"] = pending.OperationId,
                    ["deadlineUnixMs"] = deadline.ToUnixTimeMilliseconds(),
                    ["risk"] = "R0",
                    ["readOnly"] = true
                }
            }
        };

        _pending[id] = pending;
        StreamWriter stdin;
        lock (_stateLock) stdin = _stdin ?? throw TiaErrorException.WorkerUnavailable("Worker stdin 不可用。");
        await stdin.WriteLineAsync(request.ToJsonString().AsMemory(), ct);
        await stdin.FlushAsync(ct);

        var remaining = deadline - DateTimeOffset.UtcNow;
        if (remaining <= TimeSpan.Zero) remaining = TimeSpan.FromSeconds(1);
        JsonNode? result;
        try
        {
            result = await pending.Tcs.Task.WaitAsync(remaining, ct);
        }
        catch (TimeoutException)
        {
            _pending.TryRemove(id, out _);
            throw TiaErrorException.WorkerUnavailable(
                $"Worker 握手在 {Policy.TimeoutSec} 秒内未返回。");
        }
        if (result is not JsonObject obj)
            throw TiaErrorException.WorkerUnavailable("Worker 握手返回不是 JSON 对象。");
        return obj;
    }

    private JsonObject? SnapshotHandshake()
    {
        lock (_stateLock) return _handshake is null ? null : (JsonObject)_handshake.DeepClone();
    }

    private void CleanupProcess()
    {
        Process? proc;
        lock (_stateLock)
        {
            proc = _proc;
            _proc = null;
            _stdin = null;
            _workerDead = true;
        }
        if (proc is null) return;
        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* 已退出 */ }
        try { proc.Dispose(); } catch { /* 忽略 */ }
    }

    private void MarkWorkerDead()
    {
        lock (_stateLock) _workerDead = true;
    }

    private bool IsLostSession(string sessionId)
    {
        lock (_stateLock) return _lostSessions.Contains(sessionId);
    }

    private void TrackSessions(WorkerCall call, JsonNode? result)
    {
        lock (_stateLock)
        {
            if (JsonRead.GetString(result, "sessionId") is { } created)
            {
                _knownSessions.Add(created);
                _lostSessions.Remove(created);
            }
            if (result is JsonObject obj && obj["sessions"] is JsonArray sessions)
            {
                foreach (var s in sessions)
                {
                    var id = JsonRead.GetString(s, "sessionId") ?? JsonRead.GetString(s, "id");
                    if (id is not null) _knownSessions.Add(id);
                }
            }
            if (call.Method == "project_close"
                && JsonRead.GetString(call.Params, "sessionId") is { } closed)
                _knownSessions.Remove(closed);
        }
    }

    // ---------- Worker stdout 泵：有界行长、迟到响应清毒、崩溃传播 ----------

    private async Task PumpAsync(Process proc, int generation)
    {
        var reader = proc.StandardOutput;
        var sb = new StringBuilder();
        var oversized = false;
        var buffer = new char[8192];
        try
        {
            int n;
            while ((n = await reader.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                for (var i = 0; i < n; i++)
                {
                    var c = buffer[i];
                    if (c == '\n')
                    {
                        HandleWorkerLine(sb.ToString(), oversized);
                        sb.Clear();
                        oversized = false;
                    }
                    else if (c != '\r')
                    {
                        if (sb.Length < Policy.MaxResponseBytes) sb.Append(c);
                        else oversized = true; // 继续排空该行，保持流同步
                    }
                }
            }
            if (sb.Length > 0) HandleWorkerLine(sb.ToString(), oversized);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[worker-client] pump error: " + ex.Message);
        }
        finally
        {
            bool isCurrent;
            lock (_stateLock)
            {
                isCurrent = generation == _generation;
                if (isCurrent) _workerDead = true;
            }
            if (isCurrent)
            {
                foreach (var kv in _pending)
                {
                    if (_pending.TryRemove(kv.Key, out var p))
                        p.Tcs.TrySetException(TiaErrorException.WorkerUnavailable(
                            "Worker 进程已退出或 stdout 已关闭；下一次调用将尝试重启，旧会话将报告丢失。",
                            outcomeUnknown: !p.ReadOnly));
                }
            }
        }
    }

    private void HandleWorkerLine(string line, bool oversized)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        JsonNode? msg;
        try { msg = JsonNode.Parse(line); }
        catch
        {
            Console.Error.WriteLine("[worker-client] 忽略非 JSON Worker 输出行（长度 " + line.Length + "）");
            return;
        }
        if (msg is not JsonObject obj) return;
        var id = JsonRead.GetLong(obj, "id") ?? 0;
        if (id == 0) return;

        // 迟到响应到达：清毒（即使原调用已超时返回）。
        lock (_stateLock)
        {
            if (_poisonedId == id)
            {
                _poisonedId = null;
                _poisonedMethod = null;
                _poisonedOperationId = null;
            }
        }

        if (!_pending.TryRemove(id, out var pending)) return;

        if (oversized)
        {
            pending.Tcs.TrySetException(new TiaErrorException("PAYLOAD_TOO_LARGE",
                $"Worker 响应超过上限 {Policy.MaxResponseKb} KB（TIA_MCP_MAX_RESPONSE_KB），结果已丢弃；请分页或缩小范围。",
                outcomeUnknown: !pending.ReadOnly,
                details: new JsonObject { ["maxResponseKb"] = Policy.MaxResponseKb }));
            return;
        }

        if (obj["error"] is JsonObject err)
        {
            if (err["data"] is JsonObject data && JsonRead.GetString(data, "code") is not null)
            {
                pending.Tcs.TrySetException(ParseStructuredError(data, pending.ReadOnly));
            }
            else
            {
                var numeric = JsonRead.GetLong(err, "code") ?? -1;
                var message = JsonRead.GetString(err, "message") ?? "worker error";
                var code = numeric switch
                {
                    -32602 => "VALIDATION_ERROR",
                    -32601 => "UNSUPPORTED",
                    -32700 or -32600 => "VALIDATION_ERROR",
                    _ => "INTERNAL_ERROR"
                };
                pending.Tcs.TrySetException(new TiaErrorException(code, message,
                    outcomeUnknown: false,
                    details: new JsonObject { ["workerErrorCode"] = numeric }));
            }
        }
        else
        {
            pending.Tcs.TrySetResult(obj["result"]?.DeepClone());
        }
    }

    // ---------- 信封与能力文档 ----------

    public string SuccessEnvelope(string risk, string operationId, JsonNode? result,
        IEnumerable<string>? warnings = null)
    {
        var (mode, mock, generation, _) = Snapshot();
        var warn = CollectWarnings(result, warnings, mock);
        if (JsonRead.GetBool(result, "mock") == true && !mock)
        {
            mock = true;
            mode = "mock";
            warn.Add("Worker 结果标注 mock=true，已按 Mock 呈现。");
        }
        var envelope = new JsonObject
        {
            ["ok"] = true,
            ["operationId"] = operationId,
            ["mode"] = mode,
            ["mock"] = mock,
            ["risk"] = risk,
            ["warnings"] = JsonRead.Strings(warn),
            ["serverVersion"] = TiaContract.ProductVersion,
            ["protocolVersion"] = TiaContract.ProtocolVersion,
            ["workerGeneration"] = generation,
            ["result"] = result?.DeepClone()
        };
        MergeLegacyFields(envelope, result);
        return envelope.ToJsonString(Pretty);
    }

    public string ErrorEnvelope(string risk, string operationId, TiaErrorException error,
        IEnumerable<string>? warnings = null)
    {
        var (mode, mock, generation, _) = Snapshot();
        var warn = CollectWarnings(error.PartialResult, warnings, mock);
        if (mode == "unknown")
            warn.Add("Worker mode 未知（未启动或握手失败）；不得把本结果当作真实 TIA 结果。");
        var envelope = new JsonObject
        {
            ["ok"] = false,
            ["operationId"] = operationId,
            ["mode"] = mode,
            ["mock"] = mock,
            ["risk"] = risk,
            ["warnings"] = JsonRead.Strings(warn),
            ["serverVersion"] = TiaContract.ProductVersion,
            ["protocolVersion"] = TiaContract.ProtocolVersion,
            ["workerGeneration"] = generation,
            ["error"] = error.ToJson(),
            ["result"] = error.PartialResult?.DeepClone()
        };
        MergeLegacyFields(envelope, error.PartialResult);
        return envelope.ToJsonString(Pretty);
    }

    private static List<string> CollectWarnings(JsonNode? result, IEnumerable<string>? warnings, bool mock)
    {
        var warn = new List<string>();
        if (warnings != null) warn.AddRange(warnings);
        if (result is JsonObject obj && obj["warnings"] is JsonArray arr)
        {
            foreach (var w in arr)
                if (w is JsonValue v && v.TryGetValue<string>(out var s)) warn.Add(s);
        }
        if (mock && !warn.Any(w => w.Contains("MOCK", StringComparison.OrdinalIgnoreCase)))
            warn.Add("MOCK Worker：所有结果均为模拟，不接触真实 TIA/PLC。");
        return warn.Distinct().ToList();
    }

    /// <summary>把 Worker 结果字段提升到信封顶层，兼容 v0.1 调用方（sessionId/blocks/state 等）。</summary>
    private static void MergeLegacyFields(JsonObject envelope, JsonNode? result)
    {
        if (result is not JsonObject obj) return;
        foreach (var (key, value) in obj)
        {
            if (ReservedEnvelopeKeys.Contains(key)) continue;
            envelope[key] = value?.DeepClone();
        }
    }

    public JsonObject BuildCapabilitiesDocument(JsonNode? workerCapabilities, TiaErrorException? error)
    {
        string? workerPath;
        bool explicitWorker;
        string? lastError;
        JsonObject? handshake;
        lock (_stateLock)
        {
            workerPath = _workerPath;
            explicitWorker = _explicitWorker;
            lastError = _lastWorkerError;
            handshake = _handshake is null ? null : (JsonObject)_handshake.DeepClone();
        }
        var (mode, mock, generation, running) = Snapshot();

        var doc = new JsonObject
        {
            ["ok"] = error is null,
            ["mode"] = mode,
            ["mock"] = mock,
            ["server"] = new JsonObject
            {
                ["name"] = TiaContract.ServerName,
                ["version"] = TiaContract.ProductVersion,
                ["protocolVersion"] = TiaContract.ProtocolVersion,
                ["tools"] = JsonRead.Strings(TiaContract.ToolNames),
                ["prompts"] = JsonRead.Strings(TiaContract.PromptNames),
                ["resources"] = JsonRead.Strings(TiaContract.ResourceUris)
            },
            ["worker"] = new JsonObject
            {
                ["path"] = workerPath,
                ["explicit"] = explicitWorker,
                ["generation"] = generation,
                ["running"] = running,
                ["handshake"] = handshake,
                ["tiaVersion"] = JsonRead.GetString(handshake, "tiaVersion"),
                ["workerVersion"] = JsonRead.GetString(handshake, "workerVersion"),
                ["domains"] = handshake?["domains"]?.DeepClone() ?? JsonRead.Strings(TiaContract.Domains),
                ["methods"] = handshake?["methods"]?.DeepClone(),
                ["capabilities"] = workerCapabilities?.DeepClone(),
                ["lastError"] = lastError
            },
            ["policy"] = Policy.ToJson(),
            ["support"] = new JsonObject
            {
                ["tiaV20"] = "真实 Worker 目标（V20 Update 7，.NET Framework 4.8 Openness 宿主）",
                ["tiaV21"] = "仅版本探测与双宿主架构预留：V21 模块化 .NET Framework 4.8 断裂要求双适配器/双宿主；本轮不宣称 V21/V21.1 真实支持",
                ["safety"] = "Safety/F 域写入与安全下载硬拒绝，转人工 TIA Portal 流程",
                ["onlineDownloadForce"] = "本轮不开放真实执行（开关不放行）",
                ["runtimeApis"] = "在线监控等 Runtime API 为独立面，不在本 Server 内",
                ["mockPolicy"] = "不静默回退 Mock：需 TIA_MCP_ALLOW_MOCK=1 或显式指向 mock 命名的 Worker；mock 全程标注"
            }
        };
        if (error is not null) doc["error"] = error.ToJson();
        return doc;
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        Process? proc;
        StreamWriter? stdin;
        lock (_stateLock)
        {
            proc = _proc;
            stdin = _stdin;
        }
        try
        {
            if (proc is { HasExited: false } && stdin is not null)
            {
                var id = Interlocked.Increment(ref _nextId);
                var req = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id,
                    ["method"] = "shutdown",
                    ["params"] = new JsonObject
                    {
                        ["_meta"] = new JsonObject
                        {
                            ["operationId"] = TiaContract.NewOperationId(),
                            ["risk"] = "R1",
                            ["readOnly"] = false
                        }
                    }
                };
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await stdin.WriteLineAsync(req.ToJsonString().AsMemory(), cts.Token);
                await stdin.FlushAsync(cts.Token);
                await Task.Delay(200, CancellationToken.None);
            }
        }
        catch { /* 关闭阶段忽略 */ }
        finally
        {
            CleanupProcess();
            _gate.Dispose();
        }
    }
}
