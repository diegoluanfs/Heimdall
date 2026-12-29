using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Mail;

namespace Heimdall.Host.Security;

public sealed class EmailSender(IConfiguration config, IWebHostEnvironment environment, IHttpClientFactory clients)
{
    private bool Pickup => environment.IsDevelopment() && config.GetValue<bool>("Email:DevelopmentPickup");
    private bool Resend => string.Equals(config["Email:Provider"], "Resend", StringComparison.OrdinalIgnoreCase);
    public bool Available => Pickup || (!string.IsNullOrWhiteSpace(config["Email:From"]) &&
        (Resend ? !string.IsNullOrWhiteSpace(config["Email:ResendApiKey"]) : !string.IsNullOrWhiteSpace(config["Email:Host"])));

    public async Task SendAsync(string to, string subject, string link, CancellationToken ct)
    {
        if (!Available) throw new InvalidOperationException("Email delivery is not configured.");
        if (Resend && !Pickup)
        {
            // No configurable endpoint: never send API keys or confirmation links to an arbitrary host.
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.resend.com/emails");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config["Email:ResendApiKey"]);
            request.Content = JsonContent.Create(new { from = config["Email:From"], to = new[] { to }, subject, text = link });
            using var response = await clients.CreateClient("transactional-email").SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            // Do not log response payloads, recipients, tokens or credentials.
            if (!response.IsSuccessStatusCode) throw new InvalidOperationException("Transactional email delivery failed.");
            return;
        }
        using var message = new MailMessage(config["Email:From"] ?? "heimdall@localhost.invalid", to, subject, link);
        using var smtp = new SmtpClient();
        if (Pickup)
        {
            var directory = Path.GetFullPath(config["Email:PickupDirectory"] ?? ".mail");
            Directory.CreateDirectory(directory);
            smtp.DeliveryMethod = SmtpDeliveryMethod.SpecifiedPickupDirectory;
            smtp.PickupDirectoryLocation = directory;
        }
        else
        {
            smtp.Host = config["Email:Host"]!;
            smtp.Port = config.GetValue("Email:Port", 587);
            smtp.EnableSsl = true;
            smtp.Credentials = new NetworkCredential(config["Email:Username"], config["Email:Password"]);
        }
        await smtp.SendMailAsync(message, ct);
    }
}
