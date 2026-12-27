using System.Net;
using System.Net.Mail;

namespace Heimdall.Host.Security;

public sealed class EmailSender(IConfiguration config, IWebHostEnvironment environment)
{
    public bool Available => environment.IsDevelopment() && config.GetValue<bool>("Email:DevelopmentPickup") ||
        !string.IsNullOrWhiteSpace(config["Email:Host"]) && !string.IsNullOrWhiteSpace(config["Email:From"]);

    public async Task SendAsync(string to, string subject, string link, CancellationToken ct)
    {
        if (!Available) throw new InvalidOperationException("Email delivery is not configured.");
        using var message = new MailMessage(config["Email:From"] ?? "heimdall@localhost.invalid", to, subject, link);
        using var smtp = new SmtpClient();
        if (environment.IsDevelopment() && config.GetValue<bool>("Email:DevelopmentPickup"))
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
