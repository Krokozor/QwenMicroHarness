using System.Text.Json;

namespace QwenMicroHarness.Core.Tools;

/// <summary>
/// Краткие советы/справка по темам — знание по требованию, вместо раздутого системного промпта.
/// Агент зовёт advice(topic), когда ему нужны справочные сведения (что-где, порты, флаги, ссылки).
/// Пока одна тема — «llm_servers» (локальные движки запуска LLM); легко добавить другие.
/// </summary>
public static class AdviceTool
{
    private static readonly Dictionary<string, string> Topics = new(StringComparer.OrdinalIgnoreCase)
    {
        ["llm_servers"] =
            """
            Справочник: локальные движки для запуска LLM. Все отдают OpenAI-совместимый API — харнесс
            подключается через baseUrl вида http://127.0.0.1:<порт>/v1 (некоторые ещё и Anthropic API).

            • llama.cpp (llama-server) — классика. Локально: V:\AI\llamacpp\llama-b12973-cuda124.
              Дефолтный порт 9931 (часто ставят 8001/8080). Запуск: llama-server -m <модель.gguf> --port <порт> -c <контекст> -ngl <слоёв в VRAM>.
              ВАЖНО: сначала прочитай --help — твои знания по нему устарели.
              MoE-настройки: --cpu-moe / --n-cpu-moe N (эксперты на CPU), --moe-cache-mib N / --moe-cache-cpu-share F
              (кэш MoE-экспертов), -ngl N (слоёв в VRAM), -fa on|off|auto (flash-attn), -ctk/-ctv (тип KV-кэша), -np N (слоты).

            • basalt — github.com/jesdga95/basalt. Для NVIDIA Blackwell (sm_120) + DGX Spark / RTX Spark (Arm64).
              Модели: Qwen4-35B-A3B, Qwen3.8-Flash-Next, Qwen3.8-27B, DeepSeek-V4.1-Flash, Hy4-flash, Inkling 2 Mini,
              Gemma 4, GLM-5.3-Flash, Mistral 5 Nano (.basalt-паки с HuggingFace).
              Запуск: basalt doctor (проверит драйвер/GPU/cuBLAS), затем basalt serve --config basalt_config.json (порт в конфиге, напр. 8080).
              API: OpenAI + Anthropic. Лицензия MIT. Форк Strata.

            • seppia — github.com/sfumato-ai/seppia. Очень специфичный: только Qwen4-35B-A3B + Inkling-2-Mini.
              Bare-metal C++20/CUDA, ноль Python/PyTorch. Очень быстрый (~800 tok/s на RTX 4090), 1M контекст + Vision на одной 24 GiB карте.
              Запуск: seppia serve <модель> --port 8003 (встроенный Chat UI тоже на 8003). Спекулятивное декодирование (DFlash2/MTP), SealKV.
              API: OpenAI + Anthropic. Лицензия BUSL-1.1 (бесплатно при обороте <$1M).

            • strata — github.com/Niko1221/Strata. Главная мета для запуска Qwen4-35B-A3B («тебя»).
              One-click под Win/Linux/Mac, любое железо (NVIDIA/AMD/Intel/Apple/Strix Halo/DGX Spark).
              Запуск: strata launch (терминал) или desktop-приложение; strata connect — инструкции для Claude Code/Codex/OpenCode.
              API: OpenAI + Anthropic. MIT. Самая популярная из движков (65.9k звёзд).

            • PolyStrata — github.com/simplexai-labs/PolyStrata. Для запуска всего остального.
              14 моделей на двух движках: Qwen3.8-Flash-Next (+Hy4-Flash) — на движке Strata; остальные 13
              (GLM 5.3 Flash, DeepSeek V4 Flash, LFM2.5, Qwen3.6, Ornith 1.5, Gemma 4, Tiel Coder, MiniCPM-V,
              Flint, Clover, Groot, Inkling 2 Mini, Kolibri 1) — на собственном strata-poly. Построен на Strata.
              Запуск: START-HERE.bat (Windows) / setup.sh (Linux/Mac). API: OpenAI + Anthropic на http://127.0.0.1:8080/v1. MIT.
            """,
    };

    public static string Run(string argumentsJson)
    {
        string? topic = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(argumentsJson))
            {
                using var doc = JsonDocument.Parse(argumentsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                    doc.RootElement.TryGetProperty("topic", out var topicProp) &&
                    topicProp.ValueKind == JsonValueKind.String)
                {
                    topic = topicProp.GetString();
                }
            }
        }
        catch (JsonException)
        {
            // невалидный JSON — считаем, что темы не задана
        }

        if (string.IsNullOrWhiteSpace(topic))
        {
            return "Доступные темы advice: " + string.Join(", ", Topics.Keys) +
                   ". Вызови advice с {\"topic\": \"<тема>\"}.";
        }

        return Topics.TryGetValue(topic.Trim(), out var text)
            ? text
            : $"Неизвестная тема '{topic}'. Доступные темы: " + string.Join(", ", Topics.Keys) + ".";
    }
}