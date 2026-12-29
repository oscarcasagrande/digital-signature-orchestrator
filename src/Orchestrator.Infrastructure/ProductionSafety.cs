using Microsoft.Extensions.Configuration;
using Orchestrator.Application.Artifacts;
using Orchestrator.Application.Callbacks;
using Orchestrator.Application.Confirmation;
using Orchestrator.Infrastructure.Messaging;
using Orchestrator.Infrastructure.Storage;

namespace Orchestrator.Infrastructure;

/// <summary>
/// Refuses to start outside Development with settings that only make sense on a developer machine: no authentication, keys published
/// in this repository, open egress. The code defaults stay convenient for local runs and can never reach a real environment unnoticed.
/// </summary>
public static class ProductionSafety
{
    public const int MinKeyBytes = 32;
    private static readonly string[] Markers = ["dev-only", "dev-compose", "change-me", "changeme", "demo-secret", "example"];

    /// <summary>Throws listing every problem at once. Messages name the settings, never their values.</summary>
    public static void EnsureSafe(IConfiguration cfg, string environmentName, bool isApi)
    {
        if (environmentName.Equals("Development", StringComparison.OrdinalIgnoreCase)) return;
        var problems = Check(cfg, isApi);
        if (problems.Count > 0)
            throw new InvalidOperationException($"Refusing to start in environment '{environmentName}' with unsafe configuration "
                + "(set ASPNETCORE_ENVIRONMENT/DOTNET_ENVIRONMENT=Development on a developer machine):" + string.Concat(problems.Select(p => "\n - " + p)));
    }

    public static IReadOnlyList<string> Check(IConfiguration cfg, bool isApi)
    {
        var problems = new List<string>();
        void Key(string name, string fallback)
        {
            var v = cfg[name] is { Length: > 0 } s ? s : fallback;
            if (Markers.Any(m => v.Contains(m, StringComparison.OrdinalIgnoreCase))) problems.Add($"{name}: missing or a development value");
            else if (System.Text.Encoding.UTF8.GetByteCount(v) < MinKeyBytes) problems.Add($"{name}: needs at least {MinKeyBytes} bytes");
        }
        void Off(string name, string why) { if (cfg.GetValue(name, false)) problems.Add($"{name}: must be false ({why})"); }

        Key("Artifacts:SigningKey", new ArtifactOptions().SigningKey);
        Key("Confirmation:HashKey", new ConfirmationOptions().HashKey);
        Key("Callbacks:DefaultSecret", new CallbackOptions().DefaultSecret);
        if (!cfg.GetValue("Artifacts:BlockPrivateNetworks", true)) problems.Add("Artifacts:BlockPrivateNetworks: must be true (document URLs could reach internal services)");
        Off("Callbacks:AllowPrivateNetworks", "callbacks could reach internal services");
        Off("Callbacks:AllowHttp", "callbacks carry download links");
        Off("Notifications:Simulated", "codes would be written to a table instead of being delivered");
        if (!string.IsNullOrWhiteSpace(cfg["Notifications:Email:Host"]))
        {
            if (string.Equals(cfg["Notifications:Email:Security"], "None", StringComparison.OrdinalIgnoreCase)) problems.Add("Notifications:Email:Security: must be StartTls or Tls (codes would travel in clear text)");
            if (string.IsNullOrWhiteSpace(cfg["Notifications:Email:From"])) problems.Add("Notifications:Email:From: required when Notifications:Email:Host is set");
        }
        Off("Confirmation:ExposeSink", "it publishes confirmation codes");
        if ((cfg["S3:SecretKey"] ?? new S3Options().SecretKey).StartsWith("minioadmin", StringComparison.Ordinal)) problems.Add("S3:SecretKey: default MinIO credential");
        if (!isApi)
        {
            if ((cfg["RabbitMq:Password"] ?? new RabbitMqOptions().Password) == "guest") problems.Add("RabbitMq:Password: default RabbitMQ credential");
            return problems;
        }

        if (!cfg.GetValue("Auth:Enabled", false)) { problems.Add("Auth:Enabled: must be true (the API would be open)"); return problems; }
        if (string.IsNullOrWhiteSpace(cfg["Auth:Authority"])) problems.Add("Auth:Authority: required");
        if (string.IsNullOrWhiteSpace(cfg["Auth:Audience"])) problems.Add("Auth:Audience: required (tokens issued for other systems would be accepted)");
        if (!string.IsNullOrEmpty(cfg["Auth:SigningKey"])) problems.Add("Auth:SigningKey: symmetric keys are for tests only; use Auth:Authority");
        if (!cfg.GetValue("Auth:RequireHttpsMetadata", false)) problems.Add("Auth:RequireHttpsMetadata: must be true");
        return problems;
    }
}
