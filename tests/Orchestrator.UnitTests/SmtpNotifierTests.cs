using System.Net;
using System.Net.Sockets;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orchestrator.Application.Confirmation;
using Orchestrator.Application.Processes;
using Orchestrator.Application.Providers;
using Orchestrator.Infrastructure.Confirmation;
using Xunit;

namespace Orchestrator.UnitTests;

public class SmtpNotifierTests
{
    /// <summary>One-connection SMTP server: answers RCPT with <paramref name="rcptReply"/> and returns what it received.</summary>
    private static async Task<string> ServeAsync(TcpListener listener, string rcptReply)
    {
        using var client = await listener.AcceptTcpClientAsync();
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.UTF8);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
        var received = new StringBuilder();
        await writer.WriteLineAsync("220 test");
        while (await reader.ReadLineAsync() is { } line)
        {
            received.AppendLine(line);
            if (line.StartsWith("DATA", StringComparison.Ordinal))
            {
                await writer.WriteLineAsync("354 go");
                while (await reader.ReadLineAsync() is { } data && data != ".") received.AppendLine(data);
                await writer.WriteLineAsync("250 ok");
            }
            else if (line.StartsWith("QUIT", StringComparison.Ordinal)) { await writer.WriteLineAsync("221 bye"); break; }
            else await writer.WriteLineAsync(line.StartsWith("RCPT", StringComparison.Ordinal) ? rcptReply : "250 ok");
        }
        return received.ToString();
    }

    private sealed class ListLogger : ILogger<SmtpConfirmationNotifier>
    {
        public readonly List<string> Lines = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception) + exception);
    }

    private static (SmtpConfirmationNotifier Notifier, ListLogger Log) Create(int port, SmtpSecurity security = SmtpSecurity.None)
    {
        var log = new ListLogger();
        var o = new NotificationOptions { Email = new SmtpOptions { Host = "127.0.0.1", Port = port, Security = security, From = "assinatura@example.com", TimeoutSeconds = 5 } };
        return (new SmtpConfirmationNotifier(Options.Create(o), Options.Create(new ConfirmationOptions()), log), log);
    }

    private static readonly ConfirmationMessage Message = new("sig_1", "sgn_1", "EMAIL", "maria@example.com", "493817", 1);

    [Fact]
    public async Task The_code_goes_in_the_message_and_never_to_the_log()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = ServeAsync(listener, "250 ok");
        var (notifier, log) = Create(((IPEndPoint)listener.LocalEndpoint).Port);
        await notifier.SendAsync(Message, default);
        (await server).Should().Contain("493817").And.Contain("RCPT TO:<maria@example.com>").And.Contain("assinatura@example.com");
        log.Lines.Should().NotBeEmpty().And.NotContain(l => l.Contains("493817") || l.Contains("maria@"));
        listener.Stop();
    }

    [Theory]
    [InlineData("550 no such user maria@example.com", false)]
    [InlineData("451 try later", true)]
    public async Task A_refused_recipient_is_permanent_or_transient_and_the_error_does_not_quote_the_server(string reply, bool transient)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = ServeAsync(listener, reply);
        var (notifier, _) = Create(((IPEndPoint)listener.LocalEndpoint).Port);
        var e = (await notifier.Invoking(n => n.SendAsync(Message, default)).Should().ThrowAsync<OperationException>()).Which;
        e.Transient.Should().Be(transient);
        e.Message.Should().NotContain("maria@");
        listener.Stop();
    }

    [Fact]
    public async Task An_unreachable_server_is_transient_and_a_server_without_tls_never_receives_the_code()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var server = ServeAsync(listener, "250 ok");
        (await Create(port, SmtpSecurity.StartTls).Notifier.Invoking(n => n.SendAsync(Message, default)).Should().ThrowAsync<OperationException>()).Which.Transient.Should().BeTrue();
        (await server).Should().NotContain("493817");
        listener.Stop();
        (await Create(port).Notifier.Invoking(n => n.SendAsync(Message, default)).Should().ThrowAsync<OperationException>()).Which.Transient.Should().BeTrue();
    }
}
