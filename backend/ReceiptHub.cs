using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace GeneralExpenses.Api;

public interface IReceiptClient
{
    Task ReceiptChanged();
}

[Authorize]
public sealed class ReceiptHub(ReceiptStore receipts) : Hub<IReceiptClient>
{
    public async Task Watch(string receiptId)
    {
        // Авторизация подключения подтверждает личность, а эта проверка — доступ к конкретному чеку.
        if (!await receipts.CanReadAsync(receiptId, Context.ConnectionAborted))
            throw new HubException("Счёт не найден.");

        await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(receiptId), Context.ConnectionAborted);
    }

    internal static string GroupName(string receiptId) => "receipt:" + receiptId;
}

public sealed class ReceiptUpdates(IHubContext<ReceiptHub, IReceiptClient> hub, ILogger<ReceiptUpdates> log)
{
    public async Task PublishAsync(string receiptId)
    {
        // Вызываем после CommitAsync. Отправляем только сигнал: снимок выдаёт API с правами получателя.
        try { await hub.Clients.Group(ReceiptHub.GroupName(receiptId)).ReceiptChanged(); }
        catch (Exception error)
        {
            // Изменение уже сохранено. Сбой доставки не должен превращать успешную запись в ошибку API.
            log.LogWarning(error, "Не удалось отправить обновление чека {ReceiptId}.", receiptId);
        }
    }
}
