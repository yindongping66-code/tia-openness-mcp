using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TiaMcp.Server;

public sealed class WorkerRpcException : Exception
{
    public int Code { get; }
    public WorkerRpcException(string message, int code) : base(message) => Code = code;
}

/// <summary>
/// 管理 Worker 子进程（真实 Openness Worker 或 MockWorker），
/// 以逐行 JSON-RPC 2.0 通信。一个 Server 进程对应一个 Worker 进程。
/// </summary>
public sealed class WorkerClient : IAsyncDisposable
{
    private readonly Process _proc;
    private readonly StreamWriter _stdin;
    private readonly StreamReader _stdout;
    private readonly Task _pump;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly TimeSpan _defaultTimeout;
    private long _nextId;
    private volatile bool _dead;

    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public WorkerClient()
    {
        var exe = Environment.GetEnvironmentVariable("TIA_MCP_WORKER");
        if (string.IsNullOrWhiteSpace(exe))
        {
            var baseDir = AppContext.BaseDirectory;
            var candidates = new[]
            {
                Path.Combine(baseDir, "TiaMcp.Worker.exe"),
                Path.Combine(baseDir, "TiaMcp.MockWorker.exe")
            };
            exe = candidates.FirstOrDefault(File.Exists) ?? candidates[0];
        }
        if (!File.Exists(exe))
            throw new FileNotFoundException(
                "找不到 Worker 可执行文件。请用环境变量 TIA_MCP_WORKER 指向 TiaMcp.Worker.exe（真实 V20）或 TiaMcp.MockWorker.exe（mock）", exe);

        _defaultTimeout = TimeSpan.FromSeconds(
            int.TryParse(Environment.GetEnvironmentVariable("TIA_MCP_TIMEOUT_SEC"), out var t) && t > 0 ? t : 600);

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            WorkingDirectory = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory
        };

        _proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 Worker: " + exe);
        _stdin = new StreamWriter(_proc.StandardInput.BaseStream, new UTF8Encoding(false));
        _stdout = _proc.StandardOutput;
        _proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null) Console.Error.WriteLine("[worker] " + e.Data);
        };
        _proc.BeginErrorReadLine();
        _pump = Task.Run(PumpAsync);
    }

    private async Task PumpAsync()
    {
        try
        {
            while (await _stdout.ReadLineAsync() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonNode? msg;
                try { msg = JsonNode.Parse(line); }
                catch { continue; }
                if (msg is not JsonObject obj) continue;

                long id = 0;
                if (obj["id"] is JsonValue idv) idv.TryGetValue(out id);
                if (id == 0 || !_pending.Remove(id, out var tcs)) continue;

                if (obj["error"] is JsonObject err)
                {
                    var code = err["code"] is JsonValue cv && cv.TryGetValue(out int c) ? c : -1;
                    tcs.TrySetException(new WorkerRpcException(err["message"]?.GetValue<string>() ?? "worker error", code));
                }
                else
                {
                    tcs.TrySetResult(obj["result"]?.DeepClone());
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[worker-client] pump error: " + ex.Message);
        }
        finally
        {
            _dead = true;
            foreach (var kv in _pending)
                kv.Value.TrySetException(new WorkerRpcException("Worker 进程已退出或 stdout 已关闭", -1));
            _pending.Clear();
        }
    }

    public async Task<JsonNode?> CallAsync(string method, object? parameters = null, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        if (_dead) throw new WorkerRpcException("Worker 进程已退出", -1);

        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method,
            ["params"] = parameters is null ? new JsonObject() : JsonSerializer.SerializeToNode(parameters)
        };

        await _writeLock.WaitAsync(ct);
        try
        {
            await _stdin.WriteLineAsync(req.ToJsonString());
            await _stdin.FlushAsync();
        }
        finally
        {
            _writeLock.Release();
        }

        var wait = timeout ?? _defaultTimeout;
        try
        {
            return await tcs.Task.WaitAsync(wait, ct);
        }
        catch (TimeoutException)
        {
            _pending.Remove(id, out _);
            throw new TimeoutException($"{method} 在 {wait.TotalSeconds:0} 秒内未返回（TIA 冷启动/编译较慢时可调大 TIA_MCP_TIMEOUT_SEC）");
        }
        catch (OperationCanceledException)
        {
            _pending.Remove(id, out _);
            throw;
        }
    }

    public async Task<string> CallAsTextAsync(string method, object? parameters = null, CancellationToken ct = default, TimeSpan? timeout = null)
    {
        var result = await CallAsync(method, parameters, ct, timeout);
        return result is null ? "{}" : result.ToJsonString(Pretty);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_dead)
            {
                try { await CallAsync("shutdown", null, CancellationToken.None, TimeSpan.FromSeconds(3)); }
                catch { }
            }
        }
        finally
        {
            try { if (!_proc.HasExited) _proc.Kill(entireProcessTree: true); } catch { }
            _proc.Dispose();
        }
    }
}