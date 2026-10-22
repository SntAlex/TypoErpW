using TypoErp.Application.Access;
using TypoErp.Application.Catalog.Editing;
using TypoErp.Application.Catalog.Synchronization;

namespace TypoErp.Web.Catalog;

public sealed class CatalogVerificationCommandClient(
    CatalogVerificationWorker worker,
    Func<Task<AccessSession?>> session,
    ILogger<CatalogVerificationCommandClient> logger
)
{
    private Task<CatalogVerificationCommandResult>? _completion;
    private bool _submitting;
    private string? _message;

    public bool IsPending => _submitting || _completion is { IsCompleted: false };

    public string? Message =>
        _completion is { IsCompletedSuccessfully: true } finished
            ? finished.Result.Phase switch
            {
                CatalogVerificationPhase.Completed =>
                    $"Полная проверка завершена. Заново прочитано файлов: {finished.Result.Result?.CheckedFiles}.",
                CatalogVerificationPhase.Cancelled =>
                    "Полная проверка отменена. Успех не подтверждён.",
                CatalogVerificationPhase.Failed =>
                    "Полная проверка не завершена из-за ошибки. Выполните структурную сверку перед повтором.",
                _ => finished.Result.Result?.Code switch
                {
                    CatalogOperationResult.IdentityConflict =>
                        "Полная проверка не подтверждена: неоднозначная идентичность товаров. Устраните конфликт; проверены только однозначные файлы.",
                    CatalogOperationResult.Denied => "Нет доступа к полной проверке содержимого.",
                    CatalogOperationResult.LeaseLost => "Аренда утрачена. Получите её заново.",
                    _ => "Перед полной проверкой выполните успешную структурную сверку каталога.",
                },
            }
            : _message;

    public async Task StartAsync(
        CatalogLeaseToken? token,
        CancellationToken cancellationToken = default
    )
    {
        if (IsPending)
            return;
        _completion = null;
        if (token is null)
        {
            _message = "Для полной проверки получите аренду и завершите структурную сверку.";
            return;
        }
        _submitting = true;
        try
        {
            var currentSession = await session();
            cancellationToken.ThrowIfCancellationRequested();
            _completion = worker.TryStartFull(currentSession, token);
            _message = _completion is null
                ? "Фоновый запуск недоступен: другая проверка уже принята или сервер останавливается. Повторите позже."
                : "Команда полной проверки принята сервером. Итог ещё не подтверждён.";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _message = null;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Не удалось передать команду полной проверки каталога");
            _message = "Не удалось передать команду полной проверки каталога. Повторите позже.";
        }
        finally
        {
            _submitting = false;
        }
    }
}
