namespace QwenMicroHarness.Core.Tools;

/// <summary>Определение инструмента для LLM (OpenAI function schema).</summary>
public sealed record ToolDefinition(string Name, string Description, string ParametersJson);

/// <summary>
/// Все инструменты харнесса — ровно три: shell, read_file, write_file.
/// shell реализован поверх ConPTY (настоящий терминал), read/write — файлы.
/// </summary>
public static class ToolSet
{
    public static readonly IReadOnlyList<ToolDefinition> All =
    [
        new(
            "shell",
            "Run a command in a real terminal (Windows ConPTY) and return its output. " +
            "Two modes: (1) NEW command — pass 'command' (optionally interpreter='cmd' (default) or 'powershell'); " +
            "the harness waits for the process to finish, for output to go quiet, or for timeout_seconds " +
            "(default 60, -1 = wait until quiet); if the process is still running you get a session_id. " +
            "(2) EXISTING session — pass 'session_id' and optionally 'input' (typed into the terminal, Enter appended); " +
            "returns only NEW output since the last read. Use mode 2 for interactive programs, REPLs, installers " +
            "('Press any key' prompts), and to poll long-running servers (llama-server etc.). " +
            "Terminal is UTF-8. Working directory: the agent's workdir.",
            """
            {"type":"object","properties":{
              "command":{"type":"string","description":"Command to run in a NEW terminal session (cmd syntax by default). Omit when working with an existing session."},
              "interpreter":{"type":"string","enum":["cmd","powershell"],"description":"Interpreter for a new session: cmd (default) or powershell."},
              "session_id":{"type":"integer","description":"ID of an existing session to type into / read new output from."},
              "input":{"type":"string","description":"Text to type into the session (Enter is appended automatically)."},
              "timeout_seconds":{"type":"integer","description":"New session: max wait for completion (default 60; -1 = wait until output goes quiet; capped at 3600)."},
              "wait_ms":{"type":"integer","description":"Existing session: max wait for new output (default 15000)."},
              "quiet_ms":{"type":"integer","description":"Return early after this many ms with no new output (default 1200)."}
            }}
            """),
        new(
            "read_file",
            "Read a text file. Returns numbered lines ('N: text'). Without offset/limit only files up to 8 KB " +
            "are read whole; a bigger file is NOT read — the reply gives its size and line count, so pass " +
            "offset (1-based first line) and limit (max lines, default 400). Long lines are capped at 400 chars; " +
            "if truncated, continue with offset. Absolute paths go anywhere; relative paths resolve against the workdir.",
            """
            {"type":"object","properties":{
              "path":{"type":"string","description":"File path (absolute, or relative to the workdir)"},
              "offset":{"type":"integer","description":"First line to read (1-based); required for files bigger than 8 KB"},
              "limit":{"type":"integer","description":"Maximum number of lines to read (default 400)"}
            },"required":["path"]}
            """),
        new(
            "write_file",
            "Write text to a file, creating directories if needed. append=false (default) overwrites the file " +
            "completely; append=true appends. Content is written as UTF-8. Absolute paths go anywhere; relative " +
            "paths resolve against the workdir.",
            """
            {"type":"object","properties":{
              "path":{"type":"string","description":"File path (absolute, or relative to the workdir)"},
              "content":{"type":"string","description":"Full new content (or the part to append)"},
              "append":{"type":"boolean","description":"Append instead of overwrite (default false)"}
            },"required":["path","content"]}
            """),
    ];

    public static Task<string> ExecuteAsync(
        string name,
        string argumentsJson,
        string workDir,
        ShellTool shell,
        CancellationToken cancellationToken)
    {
        return name switch
        {
            "shell" => shell.RunAsync(argumentsJson, cancellationToken),
            "read_file" => Task.FromResult(SafeRun(() => FileTools.Read(argumentsJson, workDir))),
            "write_file" => Task.FromResult(SafeRun(() => FileTools.Write(argumentsJson, workDir))),
            _ => Task.FromResult($"Error: неизвестный инструмент '{name}' (доступны: shell, read_file, write_file)"),
        };
    }

    private static string SafeRun(Func<string> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex)
        {
            return $"Error: {ex.Message}";
        }
    }
}