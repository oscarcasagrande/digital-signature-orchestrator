using System.Net.Sockets;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MimeKit;
using Orchestrator.Application.Confirmation;
using Orchestrator.Application.Processes;
using Orchestrator.Application.Providers;
using Orchestrator.Application.Security;

namespace Orchestrator.Infrastructure.Confirmation;

public enum SmtpSecurity { StartTls, Tls, None }

public sealed class SmtpOptions
{
    /// <summary>Empty = e-mail is not available as a real channel.</summary>
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    /// <summary>StartTls (587), Tls (465) or None (local test servers only).</summary>
    public SmtpSecurity Security { get; set; } = SmtpSecurity.StartTls;
    public string? User { get; set; }
    public string? Password { get; set; }
    public string From { get; set; } = "";
    public string FromName { get; set; } = "Assinatura digital";
    public int TimeoutSeconds { get; set; } = 20;
}

public sealed class NotificationOptions
{
    /// <summary>Channels without a real service write the code to a development table. Default: only in the Development environment.</summary>
    public bool? Simulated { get; set; }
    public SmtpOptions Email { get; set; } = new();
}

/// <summary>Which channels can deliver a code here: e-mail when SMTP is configured, everything when the simulation is on.</summary>
public sealed class NotificationChannels(IOptions<NotificationOptions> options, IHostEnvironment environment) : IConfirmationChannels
{
    public bool Smtp => !string.IsNullOrWhiteSpace(options.Value.Email.Host);
    public bool Simulated => options.Value.Simulated ?? environment.IsDevelopment();
    public bool IsAvailable(string channel) => Simulated ? SignerPlan.ChannelNames.Contains(channel) : channel == "EMAIL" && Smtp;
}

/// <summary>Sends each message through the service of its channel. A real service always wins over the simulation.</summary>
public sealed class ChannelNotifier(NotificationChannels channels, IServiceProvider services) : IConfirmationNotifier
{
    public Task SendAsync(ConfirmationMessage m, CancellationToken ct)
    {
        if (m.Channel == "EMAIL" && channels.Smtp) return services.GetRequiredService<SmtpConfirmationNotifier>().SendAsync(m, ct);
        if (channels.Simulated) return services.GetRequiredService<SimulatedConfirmationNotifier>().SendAsync(m, ct);
        throw new OperationException($"No delivery service is configured for the channel {m.Channel}", transient: false);
    }
}

/// <summary>Delivers the code by e-mail through any SMTP server. Neither the code nor the server answers (which quote addresses) are logged.</summary>
public sealed class SmtpConfirmationNotifier(IOptions<NotificationOptions> options, IOptions<ConfirmationOptions> confirmation, ILogger<SmtpConfirmationNotifier> log)
    : IConfirmationNotifier
{
    public async Task SendAsync(ConfirmationMessage m, CancellationToken ct)
    {
        var o = options.Value.Email;
        if (!MailboxAddress.TryParse(o.From, out var from)) throw new OperationException("Notifications:Email:From is not a valid address", transient: false);
        if (!MailboxAddress.TryParse(m.Destination, out var to)) throw new OperationException("The signer e-mail address is not valid", transient: false);
        from.Name = o.FromName;

        var minutes = Math.Max(1, confirmation.Value.CodeTtlSeconds / 60);
        using var mail = new MimeMessage();
        mail.From.Add(from);
        mail.To.Add(to);
        mail.Subject = "Seu código de confirmação";
        mail.Body = new TextPart("plain")
        {
            Text = $"Seu código para confirmar a assinatura do documento é: {m.Code}\n\nEle vale por {minutes} minutos.\n\n"
                   + "Não compartilhe este código com ninguém. Se você não esperava esta mensagem, ignore-a.\n"
        };

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, o.TimeoutSeconds)));
        using var smtp = new SmtpClient();
        try
        {
            await smtp.ConnectAsync(o.Host, o.Port, o.Security switch
            {
                SmtpSecurity.Tls => SecureSocketOptions.SslOnConnect, SmtpSecurity.None => SecureSocketOptions.None, _ => SecureSocketOptions.StartTls
            }, timeout.Token);
            if (!string.IsNullOrEmpty(o.User)) await smtp.AuthenticateAsync(o.User, o.Password ?? "", timeout.Token);
            await smtp.SendAsync(mail, timeout.Token);
        }
        catch (SmtpCommandException ex)
        {
            var code = (int)ex.StatusCode;
            throw new OperationException($"The SMTP server refused the message ({ex.ErrorCode}, {code})", transient: code < 500);
        }
        catch (AuthenticationException) { throw new OperationException("The SMTP server refused the credentials", transient: true); }
        catch (Exception ex) when (ex is SocketException or IOException or SslHandshakeException or ProtocolException or NotSupportedException
                                   || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new OperationException($"The SMTP server is unreachable ({ex.GetType().Name})", transient: true);
        }
        log.LogInformation("Confirmation e-mail sent: process {ProcessId} signer {SignerId} to {Destination}", m.ProcessId, m.SignerId, SensitiveMasker.MaskEmail(m.Destination));
        // The message is already accepted: a problem while saying goodbye must not send a second code.
        try { await smtp.DisconnectAsync(true, timeout.Token); } catch (Exception) { /* ignored on purpose */ }
    }
}
