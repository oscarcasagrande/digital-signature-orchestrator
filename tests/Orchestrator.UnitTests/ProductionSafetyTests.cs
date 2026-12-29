using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Orchestrator.Application.Callbacks;
using Orchestrator.Infrastructure;
using Xunit;

namespace Orchestrator.UnitTests;

public class ProductionSafetyTests
{
    private static Dictionary<string, string?> Safe() => new()
    {
        ["Artifacts:SigningKey"] = new string('a', 32), ["Confirmation:HashKey"] = new string('b', 32), ["Callbacks:DefaultSecret"] = new string('c', 32),
        ["S3:SecretKey"] = "a-real-one", ["RabbitMq:Password"] = "a-real-one", ["Auth:Enabled"] = "true", ["Auth:Authority"] = "https://idp/realms/x",
        ["Auth:Audience"] = "orchestrator-api", ["Auth:RequireHttpsMetadata"] = "true"
    };

    private static IConfiguration Cfg(Dictionary<string, string?> v) => new ConfigurationBuilder().AddInMemoryCollection(v).Build();

    [Fact]
    public void Code_defaults_are_refused_outside_development_and_accepted_in_it()
    {
        var act = () => ProductionSafety.EnsureSafe(Cfg([]), "Production", true);
        act.Should().Throw<InvalidOperationException>().Which.Message.Should()
            .ContainAll("Auth:Enabled", "Artifacts:SigningKey", "Confirmation:HashKey", "Callbacks:DefaultSecret", "S3:SecretKey");
        ProductionSafety.EnsureSafe(Cfg([]), "Development", true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_complete_configuration_is_accepted(bool isApi) => ProductionSafety.Check(Cfg(Safe()), isApi).Should().BeEmpty();

    [Theory]
    [InlineData("Artifacts:SigningKey", "short")]
    [InlineData("Artifacts:SigningKey", "dev-compose-signing-key-change-me-0123456789")]
    [InlineData("Artifacts:BlockPrivateNetworks", "false")]
    [InlineData("Callbacks:AllowPrivateNetworks", "true")]
    [InlineData("Callbacks:AllowHttp", "true")]
    [InlineData("Confirmation:ExposeSink", "true")]
    [InlineData("Notifications:Simulated", "true")]
    [InlineData("S3:SecretKey", "minioadmin123")]
    [InlineData("Auth:Audience", "")]
    [InlineData("Auth:SigningKey", "0123456789012345678901234567890123456789")]
    [InlineData("Auth:RequireHttpsMetadata", "false")]
    public void Each_unsafe_setting_is_reported_without_its_value(string name, string value)
    {
        var v = Safe();
        v[name] = value;
        var p = ProductionSafety.Check(Cfg(v), true).Should().ContainSingle().Which;
        p.Should().StartWith(name + ":");
        if (value.Length > 8) p.Should().NotContain(value);
    }

    [Fact]
    public void Smtp_without_encryption_or_sender_is_refused()
    {
        var v = Safe();
        (v["Notifications:Email:Host"], v["Notifications:Email:Security"]) = ("smtp.example.com", "None");
        ProductionSafety.Check(Cfg(v), false).Should().HaveCount(2).And.Contain(p => p.StartsWith("Notifications:Email:Security:")).And.Contain(p => p.StartsWith("Notifications:Email:From:"));
        (v["Notifications:Email:Security"], v["Notifications:Email:From"]) = ("Tls", "a@example.com");
        ProductionSafety.Check(Cfg(v), false).Should().BeEmpty();
    }

    [Theory]
    [InlineData("64:ff9b::a9fe:a9fe", true)]   // NAT64 of 169.254.169.254
    [InlineData("2002:0a00:0001::1", true)]    // 6to4 of 10.0.0.1
    [InlineData("::127.0.0.1", true)]
    [InlineData("64:ff9b::0808:0808", false)]  // NAT64 of 8.8.8.8
    [InlineData("2606:4700:4700::1111", false)]
    public void Ipv4_embedded_in_ipv6_is_checked(string ip, bool blocked) =>
        SsrfGuard.IsPrivateOrReserved(IPAddress.Parse(ip)).Should().Be(blocked);
}
