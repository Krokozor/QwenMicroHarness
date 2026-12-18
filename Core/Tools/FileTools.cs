using System.Text;
using System.Text.Json;

namespace QwenMicroHarness.Core.Tools;

/// <summary>
/// read_file / write_file. Порт QP ReadFileTool/WriteFileTool, урезанный до минимума:
/// нумерованные строки, капы на длинный вывод, атомарная запись. Абсолютные пути —
/// куда угодно; относительные — от рабочей папки (агент доверенный, песочницы нет:
/// смысл харнесса — дать LLM власть над машиной).
/// </summary>
public static class FileTools
{
    private const int MaxLineChars = 400;
    private const int MaxOutputChars = 32_000;
    private const int DefaultLimit = 400;
    private const long MaxFileBytes = 16 * 1024 * 1024;
    private const long MaxWholeFileBytes = 8 * 1024;

    public static string Resolve(string path, string workDir)
    {
        return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(workDir, path));
    }

    public static string Read(string argumentsJson, string workDir)
    {
        if (!TryParse(argumentsJson, out var path, out var offset, out var limit, out var error))
        {
            return error!;
        }

        var fullPath = Resolve(path!, workDir);
        if (!File.Exists(fullPath))
        {
            return $"Error: file not found: {path}";
        }

        var size = new FileInfo(fullPath).Length;
        if (size > MaxFileBytes)
        {
            return $"Error: file too large ({size / 1024 / 1024} MB > 16 MB cap). " +
                   "Use shell to slice it (e.g. Get-Content -TotalCount / -Tail) instead of reading whole.";
        }

        // Диапазон не задан — читаем целиком, но только если файл небольшой.
        if (offset is null && limit is null && size > MaxWholeFileBytes)
        {
            return TooLargeToReadWhole(fullPath, size);
        }

        var lines = File.ReadAllLines(fullPath);
        if (lines.Length == 0)
        {
            return $"{fullPath} — empty file (0 lines)";
        }

        var start = Math.Max(offset ?? 1, 1);
        if (start > lines.Length)
        {
            return $"{fullPath} — offset {start} is beyond the end of file ({lines.Length} lines); nothing to read.";
        }

        var count = Math.Max(limit ?? DefaultLimit, 1);
        var end = Math.Min(start + count - 1, lines.Length);

        var builder = new StringBuilder();
        builder.Append(fullPath).Append(" — lines ").Append(start).Append('-').Append(end)
            .Append(" of ").Append(lines.Length).Append('\n');

        var truncated = false;
        var nextOffset = 0;
        for (var i = start - 1; i < end; i++)
        {
            var line = lines[i];
            var rendered = line.Length > MaxLineChars
                ? line[..MaxLineChars] + "… [+" + (line.Length - MaxLineChars) + " chars]"
                : line;
            if (i > start - 1 && builder.Length + rendered.Length > MaxOutputChars)
            {
                truncated = true;
                nextOffset = i + 1;
                break;
            }

            builder.Append(i + 1).Append(": ").Append(rendered).Append('\n');
        }

        if (truncated)
        {
            builder.Append("... (output cap reached — re-read from line ").Append(nextOffset)
                .Append(" via offset to continue)");
        }

        return builder.ToString();
    }

    public static string Write(string argumentsJson, string workDir)
    {
        if (!TryParseWrite(argumentsJson, out var path, out var content, out var append, out var error))
        {
            return error!;
        }

        var fullPath = Resolve(path!, workDir);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (append)
        {
            File.AppendAllText(fullPath, content!, new UTF8Encoding(false));
        }
        else
        {
            // Атомарная запись: сбой посреди записи не оставляет полудокумент.
            var tmp = fullPath + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
            File.WriteAllText(tmp, content!, new UTF8Encoding(false));
            File.Move(tmp, fullPath, overwrite: true);
        }

        var bytes = new FileInfo(fullPath).Length;
        return $"{(append ? "appended" : "wrote")} {content!.Length} chars " +
               $"({bytes} bytes total) to {fullPath}";
    }

    private static string TooLargeToReadWhole(string fullPath, long size)
    {
        var lines = 0;
        foreach (var _ in File.ReadLines(fullPath))
        {
            lines++;
        }

        var tail = lines > DefaultLimit
            ? $", offset={lines - DefaultLimit + 1} limit={DefaultLimit} for the tail"
            : string.Empty;
        return $"{fullPath} — {size / 1024} KB, {lines} lines: too large to read whole. " +
               "Nothing was read — pass offset/limit to read a range " +
               $"(e.g. offset=1 limit={DefaultLimit} for the head{tail}).";
    }

    private static bool TryParse(
        string argumentsJson,
        out string? path,
        out int? offset,
        out int? limit,
        out string? error)
    {
        path = null;
        offset = null;
        limit = null;
        error = null;

        JsonElement root;
        try
        {
            root = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson).RootElement;
        }
        catch (JsonException ex)
        {
            error = $"Error: read_file аргументы — невалидный JSON: {ex.Message}";
            return false;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "Error: read_file аргументы должны быть JSON-объектом";
            return false;
        }

        if (root.TryGetProperty("path", out var pathProp) && pathProp.ValueKind == JsonValueKind.String)
        {
            path = pathProp.GetString();
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Error: read_file требует 'path'";
            return false;
        }

        if (root.TryGetProperty("offset", out var offsetProp) && offsetProp.ValueKind == JsonValueKind.Number)
        {
            offset = offsetProp.GetInt32();
        }

        if (root.TryGetProperty("limit", out var limitProp) && limitProp.ValueKind == JsonValueKind.Number)
        {
            limit = limitProp.GetInt32();
        }

        return true;
    }

    private static bool TryParseWrite(
        string argumentsJson,
        out string? path,
        out string? content,
        out bool append,
        out string? error)
    {
        path = null;
        content = null;
        append = false;
        error = null;

        JsonElement root;
        try
        {
            root = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson).RootElement;
        }
        catch (JsonException ex)
        {
            error = $"Error: write_file аргументы — невалидный JSON: {ex.Message}";
            return false;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            error = "Error: write_file аргументы должны быть JSON-объектом";
            return false;
        }

        if (root.TryGetProperty("path", out var pathProp) && pathProp.ValueKind == JsonValueKind.String)
        {
            path = pathProp.GetString();
        }

        if (root.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.String)
        {
            content = contentProp.GetString();
        }

        if (root.TryGetProperty("append", out var appendProp) && appendProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            append = appendProp.GetBoolean();
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "Error: write_file требует 'path'";
            return false;
        }

        if (content is null)
        {
            error = "Error: write_file требует 'content' (строка; для пустого файла — \"\")";
            return false;
        }

        return true;
    }
}