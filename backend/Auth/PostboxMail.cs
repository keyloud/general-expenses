using System.Net;
using System.Net.Mail;

namespace GeneralExpenses.Api.Auth;

public sealed class PostboxMail(IConfiguration configuration)
{
    public bool Configured => !string.IsNullOrEmpty(configuration["Postbox:User"]) &&
        !string.IsNullOrEmpty(configuration["Postbox:Password"]) &&
        MailAddress.TryCreate(configuration["Postbox:From"], out _);

    public async Task Send(string address, string subject, string body, CancellationToken ct)
    {
        using var message = new MailMessage(new MailAddress(configuration["Postbox:From"]!, "Поровну"),
            new MailAddress(address)) { Subject = subject, Body = body };
        using var client = new SmtpClient(configuration["Postbox:Host"] ?? "postbox.cloud.yandex.net",
            configuration.GetValue("Postbox:Port", 587))
        {
            EnableSsl = true,
            Credentials = new NetworkCredential(configuration["Postbox:User"], configuration["Postbox:Password"])
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        await client.SendMailAsync(message, timeout.Token);
    }
}
