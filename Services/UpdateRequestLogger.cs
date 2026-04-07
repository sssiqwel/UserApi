namespace UserApi.Services;

/// <summary>
/// Задание 5: фиксация каждого запроса на обновление — время, операция, результат (успех/неуспех).
/// Пишет в файл <c>logs/update-requests.log</c> и дублирует в консоль через <see cref="ILogger"/>.
/// </summary>
public sealed class UpdateRequestLogger(IHostEnvironment environment, ILogger<UpdateRequestLogger> logger)
{
    private static readonly object Sync = new();
    private readonly string _filePath = Path.Combine(environment.ContentRootPath, "logs", "update-requests.log");

    /// <param name="operation">Краткое имя операции (например, путь API).</param>
    /// <param name="success">Успешно ли завершилось обновление данных.</param>
    /// <param name="detail">Доп. контекст (id пользователя, текст ошибки).</param>
    public void Log(string operation, bool success, string? detail = null)
    {
        var when = DateTimeOffset.Now;
        var result = success ? "SUCCESS" : "FAILED";
        var line = $"{when:O}\t{operation}\t{result}\t{detail ?? string.Empty}";

        try
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            lock (Sync)
                File.AppendAllText(_filePath, line + Environment.NewLine);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Не удалось записать строку в файл лога обновлений.");
        }

        if (success)
            logger.LogInformation("Обновление данных: {Operation} — {Result} ({Detail})", operation, result, detail ?? "—");
        else
            logger.LogWarning("Обновление данных: {Operation} — {Result} ({Detail})", operation, result, detail ?? "—");
    }
}
