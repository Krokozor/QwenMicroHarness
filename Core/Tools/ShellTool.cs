using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QwenMicroHarness.Core.Tools;

/// <summary>Одна PTY-сессия: процесс на псевдоконсоли + курсоры чтения.</summary>
public sealed class ShellSession
{
    public required int Id { get; init; }
    public required PtyProcess Pty { get; init; }
    public required string Command { get; init; }
    public required string LogPath { get; init; }
    public DateTime StartedAt { get; } = DateTime.Now;

    /// <summary>Сколько байт лога прочитал агент (его курсор).</summary>
    public long AgentCursor { get; set; }

    /// <summary>Персистентный UTF-8 декодер агента (чанк может оборвать последовательность).</summary>
    public Decoder AgentDecoder { get; } = Encoding.UTF8.GetDecoder();

    /// <summary>Курсор/декодер для UI-чтения (отдельные от агентского — не воруем друг у друга вывод).</summary>
    public long UiCursor { get; set; }
    public Decoder UiDecoder { get; set; } = Encoding.UTF8.GetDecoder();

    public int? ExitCode { get; set; }
    public bool Exited => ExitCode.HasValue;
}

/// <summary>Снимок сессии для UI (/api/console/sessions).</summary>
public sealed record SessionInfo(
    int Id,
    string Command,
    DateTime StartedAt,
    bool Running,
    int? ExitCode,
    long LogSize);

/// <summary>
/// Инструмент shell: команды в настоящих терминалах (ConPTY).
///
/// Модель — «сессии»:
/// • shell(command=...)            — новый процесс на псевдоконсоли; ждём завершения,
///                                   тишины вывода или таймаута; если процесс жив —
///                                   возвращаем session_id для продолжения.
/// • shell(session_id=N, input=..) — напечатать в существующую сессию (Enter в конце),
///                                   вернуть НОВЫЙ вывод с момента прошлого чтения.
/// • shell(session_id=N)           — просто прочитать новый вывод / проверить статус.
///
/// Это даёт и one-shot команды (exit code), и интерактивные REPL/установщики
/// («Press any key»), и живые серверы (llama-server и т.п.) одним тулзом.
/// </summary>
public sealed partial class ShellTool : IDisposable
{
    private const int MaxOutputChars = 32_000;
    private const int PollMs = 120;

    private readonly object _gate = new();
    private readonly Dictionary<int, ShellSession> _sessions = [];
    private int _nextId = 1;
    private readonly string _sessionsDir;
    private readonly Func<string> _workDirProvider;

    public ShellTool(string dataDir, Func<string> workDirProvider)
    {
        _sessionsDir = Path.Combine(dataDir, "sessions");
        Directory.CreateDirectory(_sessionsDir);
        _workDirProvider = workDirProvider;
    }

    /// <summary>Преамбула PowerShell: UTF-8 кодировки консоли + тишина progress-шума.</summary>
    internal const string PowerShellPreamble =
        "[Console]::InputEncoding=[Text.Encoding]::UTF8; " +
        "[Console]::OutputEncoding=[Text.Encoding]::UTF8; " +
        "$ProgressPreference='SilentlyContinue'; ";

    // ── Публичное API тулзы ────────────────────────────────────────────────────────────

    public async Task<string> RunAsync(string argumentsJson, CancellationToken cancellationToken)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson);
        }
        catch (JsonException ex)
        {
            return $"Error: аргументы shell — невалидный JSON: {ex.Message}";
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return "Error: аргументы shell должны быть JSON-объектом";
            }

            var command = GetString(root, "command");
            var input = GetString(root, "input");
            var interpreter = GetString(root, "interpreter");
            var sessionId = TryGetInt(root, "session_id");
            var keys = GetStringArray(root, "keys");
            var enter = GetBool(root, "enter") ?? true;
            var timeoutSeconds = TryGetInt(root, "timeout_seconds") ?? 60;
            var waitMs = TryGetInt(root, "wait_ms") ?? 15_000;
            var quietMs = TryGetInt(root, "quiet_ms") ?? 1_200;

            quietMs = Math.Clamp(quietMs, 200, 30_000);
            waitMs = Math.Clamp(waitMs, 200, 300_000);
            timeoutSeconds = timeoutSeconds < 0 ? -1 : Math.Clamp(timeoutSeconds, 1, 3_600);

            if (sessionId is not null)
            {
                if (!string.IsNullOrWhiteSpace(command))
                {
                    return "Error: передай либо command (новая сессия), либо session_id (существующая), не оба";
                }

                return await ContinueSessionAsync(sessionId.Value, input, keys, enter, waitMs, quietMs, cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(command))
            {
                return "Error: нужен command (запустить новую команду) или session_id (продолжить сессию)";
            }

            return await StartSessionAsync(command, interpreter, timeoutSeconds, quietMs, cancellationToken);
        }
    }

    // ── Новая сессия ───────────────────────────────────────────────────────────────────

    private async Task<string> StartSessionAsync(
        string command, string? interpreter, int timeoutSeconds, int quietMs, CancellationToken ct)
    {
        int id;
        ShellSession session;
        try
        {
            var commandLine = BuildCommandLine(command, interpreter);
            var workDir = _workDirProvider();
            Directory.CreateDirectory(workDir);

            lock (_gate)
            {
                id = _nextId++;
            }

            var logPath = Path.Combine(_sessionsDir, $"session_{id}.log");
            var pty = PtyProcess.Start(commandLine, workDir, logPath);
            session = new ShellSession { Id = id, Pty = pty, Command = command, LogPath = logPath };
            lock (_gate)
            {
                _sessions[id] = session;
            }
        }
        catch (Exception ex)
        {
            return $"Error: не удалось запустить терминал: {ex.Message}";
        }

        // Ждём: выход процесса | тишина вывода | таймаут.
        var started = DateTime.UtcNow;
        var deadline = timeoutSeconds < 0 ? DateTime.MaxValue : started.AddSeconds(timeoutSeconds);
        var lastSize = -1L;
        var lastChange = DateTime.UtcNow;
        var exitCode = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var size = LogSize(session);
            if (size != lastSize)
            {
                lastSize = size;
                lastChange = DateTime.UtcNow;
            }

            if (TryGetExit(session, out exitCode))
            {
                break;
            }

            if (size > 0 && (DateTime.UtcNow - lastChange).TotalMilliseconds >= quietMs)
            {
                break;
            }

            if (DateTime.UtcNow >= deadline)
            {
                break;
            }

            await Task.Delay(PollMs, ct);
        }

        // Дочитываем хвост после выхода (лог мог дописаться между проверками).
        await Task.Delay(PollMs, CancellationToken.None);
        var exited = TryGetExit(session, out exitCode);
        var output = ReadAgentOutput(session);

        var header = exited
            ? $"[session {id}] завершён, exit code {exitCode}."
            : $"[session {id}] процесс ещё работает (pid {session.Pty.Pid}).";

        var sb = new StringBuilder();
        sb.Append(header);
        if (output.Length > 0)
        {
            sb.Append('\n').Append(output);
        }
        else
        {
            sb.Append(exited ? " Вывода нет." : " Вывода пока нет.");
        }

        if (!exited)
        {
            sb.Append("\nДальше: shell(session_id=").Append(id)
              .Append(", input=\"...\") — напечатать в терминал; ")
              .Append("shell(session_id=").Append(id)
              .Append(") — прочитать новый вывод. Лог: ").Append(session.LogPath);
        }

        return sb.ToString();
    }

    // ── Продолжение сессии ─────────────────────────────────────────────────────────────

    private async Task<string> ContinueSessionAsync(
        int sessionId, string? input, IReadOnlyList<string>? keys, bool enter, int waitMs, int quietMs, CancellationToken ct)
    {
        ShellSession session;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out session!))
            {
                var known = _sessions.Count == 0
                    ? "сессий нет"
                    : "известные: " + string.Join(", ", _sessions.Keys);
                return $"Error: сессия {sessionId} не найдена ({known})";
            }
        }

        var hasInput = !string.IsNullOrEmpty(input);
        var hasKeys = keys is { Count: > 0 };
        if (hasInput || hasKeys)
        {
            if (session.Exited)
            {
                return $"[session {sessionId}] процесс уже завершился (exit code {session.ExitCode}). " +
                       "Новый ввод невозможен — запусти новую сессию через command.";
            }

            var bytes = BuildInputBytes(input, keys, enter, out var keyError);
            if (keyError is not null)
            {
                return $"Error: {keyError}";
            }

            try
            {
                if (bytes.Length > 0)
                {
                    session.Pty.Send(bytes);
                }
            }
            catch (Exception ex)
            {
                return $"Error: не удалось отправить ввод в сессию {sessionId}: {ex.Message}";
            }
        }

        // Ждём новый вывод: тишина после первых байт | waitMs.
        var baseline = LogSize(session);
        var started = DateTime.UtcNow;
        var deadline = started.AddMilliseconds(waitMs);
        var lastSize = baseline;
        var lastChange = DateTime.UtcNow;

        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var size = LogSize(session);
            if (size != lastSize)
            {
                lastSize = size;
                lastChange = DateTime.UtcNow;
            }

            if (size > baseline && (DateTime.UtcNow - lastChange).TotalMilliseconds >= quietMs)
            {
                break;
            }

            if (TryGetExit(session, out _))
            {
                // Даем log-писателю дренироваться.
                await Task.Delay(PollMs, CancellationToken.None);
                break;
            }

            await Task.Delay(PollMs, ct);
        }

        var exitedNow = TryGetExit(session, out var exitCode);
        var output = ReadAgentOutput(session);

        var sb = new StringBuilder();
        sb.Append(exitedNow
            ? $"[session {sessionId}] завершился, exit code {exitCode}."
            : $"[session {sessionId}] работает.");
        sb.Append(output.Length > 0 ? "\n" + output : " Нового вывода нет.");
        return sb.ToString();
    }

    // ── Чтение/декодирование ───────────────────────────────────────────────────────────

    /// <summary>Прочитать новый вывод агента (от AgentCursor до EOF), декодировать, почистить.</summary>
    private string ReadAgentOutput(ShellSession session)
    {
        lock (session)
        {
            var length = LogSize(session);
            if (session.AgentCursor >= length)
            {
                return string.Empty;
            }

            var toRead = (int)Math.Min(length - session.AgentCursor, 4 * 1024 * 1024);
            var buffer = new byte[toRead];
            int read;
            using (var fs = new FileStream(session.LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                fs.Seek(session.AgentCursor, SeekOrigin.Begin);
                read = fs.Read(buffer, 0, toRead);
            }

            session.AgentCursor += read;
            var chars = new char[buffer.Length];
            var count = session.AgentDecoder.GetChars(buffer, 0, read, chars, 0);
            var text = new string(chars, 0, count);
            return CapOutput(CleanOutput(text));
        }
    }

    /// <summary>Чтение для UI: байты от `from` до конца (свой курсор, свой декодер).</summary>
    public (string Text, long NextFrom) ReadForUi(int sessionId, long from, int maxBytes = 256 * 1024)
    {
        ShellSession session;
        lock (_gate)
        {
            if (!_sessions.TryGetValue(sessionId, out session!))
            {
                return ("", from);
            }
        }

        lock (session)
        {
            if (from != session.UiCursor)
            {
                // Клиент перезапустился/пришёл с другого офсета — сбрасываем состояние.
                session.UiCursor = from;
                session.UiDecoder = Encoding.UTF8.GetDecoder();
            }

            var length = LogSize(session);
            if (session.UiCursor >= length)
            {
                return ("", session.UiCursor);
            }

            var toRead = (int)Math.Min(length - session.UiCursor, maxBytes);
            var buffer = new byte[toRead];
            int read;
            using (var fs = new FileStream(session.LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                fs.Seek(session.UiCursor, SeekOrigin.Begin);
                read = fs.Read(buffer, 0, toRead);
            }

            session.UiCursor += read;
            var chars = new char[buffer.Length];
            var count = session.UiDecoder.GetChars(buffer, 0, read, chars, 0);
            return (CleanOutput(new string(chars, 0, count)), session.UiCursor);
        }
    }

    private static long LogSize(ShellSession session)
    {
        try
        {
            return new FileInfo(session.LogPath).Length;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static bool TryGetExit(ShellSession session, out int exitCode)
    {
        if (session.Exited)
        {
            exitCode = session.ExitCode ?? 0;
            return true;
        }

        // Хэндл процесса всегда жив (PtyProcess держит его до Dispose) — спрашиваем
        // напрямую у Win32, без Process.GetProcessById (тот на зомби-процессах капризен).
        if (session.Pty.HasExited)
        {
            session.ExitCode = session.Pty.ExitCode;
            exitCode = session.ExitCode.Value;
            return true;
        }

        exitCode = 0;
        return false;
    }

    // ── Управление сессиями (UI) ───────────────────────────────────────────────────────

    public IReadOnlyList<SessionInfo> ListSessions()
    {
        List<ShellSession> snapshot;
        lock (_gate)
        {
            snapshot = [.. _sessions.Values];
        }

        var result = new List<SessionInfo>(snapshot.Count);
        foreach (var session in snapshot)
        {
            var exited = TryGetExit(session, out var code);
            result.Add(new SessionInfo(
                session.Id,
                session.Command,
                session.StartedAt,
                !exited,
                exited ? code : null,
                LogSize(session)));
        }

        return result;
    }

    public bool Kill(int sessionId)
    {
        ShellSession session;
        lock (_gate)
        {
            if (!_sessions.Remove(sessionId, out session!))
            {
                return false;
            }
        }

        try
        {
            using var process = Process.GetProcessById(session.Pty.Pid);
            process.Kill(entireProcessTree: true);
        }
        catch
        {
            // уже мёртв
        }

        session.Pty.Dispose();
        return true;
    }

    public void Dispose() => DisposeAll();

    public void DisposeAll()
    {
        List<ShellSession> snapshot;
        lock (_gate)
        {
            snapshot = [.. _sessions.Values];
            _sessions.Clear();
        }

        foreach (var session in snapshot)
        {
            try
            {
                session.Pty.Dispose();
            }
            catch
            {
                // уже мёртв
            }
        }
    }

    // ── Вспомогательное ────────────────────────────────────────────────────────────────

    private static string BuildCommandLine(string command, string? interpreter)
    {
        if (string.Equals(interpreter, "powershell", StringComparison.OrdinalIgnoreCase))
        {
            var script = PowerShellPreamble + command;
            return "powershell -NoProfile -EncodedCommand " +
                   Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        }

        // cmd: UTF-8 кодировка консоли + команда.
        return "cmd /c chcp 65001 >nul & " + command;
    }

    /// <summary>
    /// Ввод → байты: текст ( \n → \r) + авто-Enter после текста (если enter != false) + спецклавиши из keys.
    /// Прежнее поведение сохранено: input «печатает и отправляет» (Enter в конце). Неизвестное имя
    /// клавиши → keyError (вызывающий вернёт ошибку модели).
    /// </summary>
    private static byte[] BuildInputBytes(string? input, IReadOnlyList<string>? keys, bool enter, out string? keyError)
    {
        keyError = null;
        var bytes = new List<byte>();

        var normalized = (input ?? string.Empty).Replace("\r\n", "\n").Replace("\r", "\n");
        if (normalized.Length > 0 && !normalized.EndsWith('\n') && enter)
        {
            normalized += "\n"; // авто-Enter после текста
        }

        foreach (var ch in normalized)
        {
            if (ch == '\n')
            {
                bytes.Add(0x0D); // Enter
            }
            else
            {
                bytes.AddRange(Encoding.UTF8.GetBytes(ch.ToString()));
            }
        }

        if (keys is { Count: > 0 })
        {
            foreach (var key in keys)
            {
                if (!TryGetKeyBytes(key, out var keyBytes))
                {
                    keyError = $"неизвестная клавиша '{key}' (доступно: enter, tab, escape, backspace, " +
                               "ctrl_c, ctrl_d, up, down, left, right, home, end, delete, insert, " +
                               "pageup, pagedown, f1-f12)";
                    return [];
                }

                bytes.AddRange(keyBytes);
            }
        }

        return [.. bytes];
    }

    /// <summary>Спецклавиша → байты терминала (ANSI/VT-последовательности + контрольные коды).</summary>
    private static bool TryGetKeyBytes(string key, out byte[] bytes)
    {
        static byte[] Seq(params int[] codes)
        {
            var result = new byte[codes.Length];
            for (var i = 0; i < codes.Length; i++)
            {
                result[i] = (byte)codes[i];
            }

            return result;
        }

        const byte Esc = 0x1B;
        bytes = key.Trim().ToLowerInvariant() switch
        {
            "enter" or "return" => [0x0D],
            "tab" => [0x09],
            "escape" or "esc" => [Esc],
            "backspace" => [0x08],
            "ctrl_c" => [0x03],
            "ctrl_d" => [0x04],
            "up" => Seq(Esc, '[', 'A'),
            "down" => Seq(Esc, '[', 'B'),
            "right" => Seq(Esc, '[', 'C'),
            "left" => Seq(Esc, '[', 'D'),
            "home" => Seq(Esc, '[', 'H'),
            "end" => Seq(Esc, '[', 'F'),
            "delete" or "del" => Seq(Esc, '[', '3', '~'),
            "insert" or "ins" => Seq(Esc, '[', '2', '~'),
            "pageup" => Seq(Esc, '[', '5', '~'),
            "pagedown" => Seq(Esc, '[', '6', '~'),
            "f1" => Seq(Esc, 'O', 'P'),
            "f2" => Seq(Esc, 'O', 'Q'),
            "f3" => Seq(Esc, 'O', 'R'),
            "f4" => Seq(Esc, 'O', 'S'),
            "f5" => Seq(Esc, '[', '1', '5', '~'),
            "f6" => Seq(Esc, '[', '1', '7', '~'),
            "f7" => Seq(Esc, '[', '1', '8', '~'),
            "f8" => Seq(Esc, '[', '1', '9', '~'),
            "f9" => Seq(Esc, '[', '2', '0', '~'),
            "f10" => Seq(Esc, '[', '2', '1', '~'),
            "f11" => Seq(Esc, '[', '2', '3', '~'),
            "f12" => Seq(Esc, '[', '2', '4', '~'),
            _ => [],
        };
        return bytes.Length > 0;
    }

    [GeneratedRegex("\x1B\\[[0-9;?]*[ -/]*[@-~]|\x1B\\][^\x07\x1B]*(?:\x07|\x1B\\\\)|\x1B[@-Z\\\\-_]")]
    private static partial Regex AnsiRegex();

    /// <summary>
    /// Очистка вывода терминала для модели/UI: ANSI-последовательности прочь,
    /// progress-бары (одиночный \r) сворачиваются к последнему состоянию.
    /// </summary>
    internal static string CleanOutput(string raw)
    {
        var text = AnsiRegex().Replace(raw, string.Empty);
        text = text.Replace("\r\n", "\n");

        var lines = text.Split('\n')
            .Select(line =>
            {
                var idx = line.LastIndexOf('\r');
                return idx >= 0 ? line[(idx + 1)..] : line;
            });

        return string.Join("\n", lines).TrimEnd('\n');
    }

    private static string CapOutput(string text)
    {
        if (text.Length <= MaxOutputChars)
        {
            return text;
        }

        var kept = text[^MaxOutputChars..];
        return $"... [вывод обрезан: показаны последние {MaxOutputChars} символов] ...\n" + kept;
    }

    private static string? GetString(JsonElement root, string name)
    {
        return root.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    private static int? TryGetInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.Number when prop.TryGetInt32(out var value) => value,
            JsonValueKind.String when int.TryParse(prop.GetString(), out var value) => value,
            _ => null,
        };
    }

    private static IReadOnlyList<string>? GetStringArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop) || prop.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var list = new List<string>();
        foreach (var item in prop.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } value)
            {
                list.Add(value);
            }
        }

        return list.Count > 0 ? list : null;
    }

    private static bool? GetBool(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(prop.GetString(), out var value) => value,
            _ => null,
        };
    }
}