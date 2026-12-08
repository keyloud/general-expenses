using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Authorization;

namespace GeneralExpenses.Api;

[ApiController]
public sealed class InvitationsController(InvitationStore invites) : ControllerBase
{
    [HttpPost("api/receipts/{receiptId}/invite")]
    [EnableRateLimiting("receipt-invitations")]
    public Task<ActionResult<InvitationCode>> IssueShared(string receiptId, CancellationToken ct) =>
        Execute(() => invites.IssueShared(receiptId, ct));

    [HttpPost("api/receipts/{receiptId}/invite/rotate")]
    [EnableRateLimiting("receipt-invitations")]
    public Task<ActionResult<InvitationCode>> RotateShared(string receiptId, InvitationCode input, CancellationToken ct) =>
        Execute(() => invites.RotateShared(receiptId, input.Token, ct));

    [HttpPost("api/invitations/shared/preview")]
    [AllowAnonymous]
    [EnableRateLimiting("receipt-invitations")]
    public Task<ActionResult<SharedInvitationInfo>> PreviewShared(InvitationCode input, CancellationToken ct) =>
        Execute(() => User.Identity?.IsAuthenticated == true
            ? invites.PreviewShared(input.Token, ct) : invites.PreviewShared(input.Token, ct, anonymous: true));

    [HttpPost("api/invitations/shared/name")]
    [EnableRateLimiting("receipt-invitations")]
    public Task<ActionResult<SharedNameAvailability>> CheckSharedName(SharedInvitationName input, CancellationToken ct) =>
        Execute(() => invites.CheckSharedName(input, ct));

    [HttpPost("api/invitations/shared/accept")]
    [EnableRateLimiting("receipt-invitations")]
    public Task<ActionResult<JoinedReceipt>> AcceptShared(SharedInvitationJoin input, CancellationToken ct) =>
        Execute(() => invites.AcceptShared(input, ct));

    [HttpPost("api/invitations/shared/share")]
    [EnableRateLimiting("telegram-invitation-share")]
    public Task<ActionResult<PreparedInvitation>> ShareShared(InvitationCode input,
        [FromServices] TelegramInvitationShare telegram, CancellationToken ct) => Execute(async () =>
    {
        var invitation = await invites.ReadSharedForSharing(input.Token, ct);
        return await telegram.PrepareShared(input.Token, invitation, ct);
    });

    [HttpPost("api/receipts/{receiptId}/participants/{personId}/invite")]
    public Task<ActionResult<InvitationCode>> Issue(string receiptId, string personId, CancellationToken ct) =>
        Execute(() => invites.Issue(receiptId, personId, ct));

    // Передаём секрет в теле запроса: путь запроса попадает в журналы сервера.
    [HttpPost("api/invitations/preview")]
    public Task<ActionResult<InvitationInfo>> Preview(InvitationCode input, CancellationToken ct) =>
        Execute(() => invites.Preview(input.Token, ct));

    [HttpPost("api/invitations/accept")]
    public Task<ActionResult<JoinedReceipt>> Accept(InvitationCode input, CancellationToken ct) =>
        Execute(() => invites.Accept(input.Token, ct));

    [HttpPost("api/invitations/share")]
    public Task<ActionResult<PreparedInvitation>> Share(InvitationCode input, [FromServices] TelegramInvitationShare telegram,
        CancellationToken ct) => Execute(async () =>
    {
        var invitation = await invites.ReadForSharing(input.Token, ct);
        return await telegram.Prepare(input.Token, invitation, ct);
    });

    private async Task<ActionResult<T>> Execute<T>(Func<Task<T>> action)
    {
        try { return Ok(await action()); }
        catch (ReceiptException error)
        {
            return Problem(statusCode: error.Status, title: error.Message,
                extensions: error.Code is { } code ? new Dictionary<string, object?> { ["code"] = code } : null);
        }
    }
}
