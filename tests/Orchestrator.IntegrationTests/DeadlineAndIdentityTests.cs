using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orchestrator.Application.Workflow;
using Orchestrator.Domain.StateMachines;
using Orchestrator.Infrastructure.Persistence;
using Xunit;

namespace Orchestrator.IntegrationTests;

[Collection("integration")]
public class DeadlineAndIdentityTests(TestFixture f)
{
    private const string PersonData = "[{\"type\":\"PERSON_DATA\",\"required\":true}]";
    private const string WithSelfie = "[{\"type\":\"PERSON_DATA\",\"required\":true},{\"type\":\"LIVENESS\",\"required\":true}]";

    private static string Body(Action<JsonObject> change, string? callbackJson = null)
    {
        var o = JsonNode.Parse(TestFixture.Payload("DL-" + Guid.NewGuid().ToString("N")[..8], callbackJson: callbackJson))!.AsObject();
        change(o);
        return o.ToJsonString();
    }

    private static Action<JsonObject> Signer(Action<JsonObject> change) => o => change(o["signers"]![0]!.AsObject());

    private async Task<string> CreateAsync(string body)
    {
        var r = await f.CreateAsync(Guid.NewGuid().ToString(), body);
        r.StatusCode.Should().Be(HttpStatusCode.Accepted, await r.Content.ReadAsStringAsync());
        return (await r.JsonAsync()).GetProperty("processId").GetString()!;
    }

    private async Task RefusedAsync(string body, string field)
    {
        var r = await f.CreateAsync(Guid.NewGuid().ToString(), body);
        r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await r.JsonAsync()).GetProperty("errors").TryGetProperty(field, out _).Should().BeTrue(field);
    }

    private async Task PassDeadlineAsync(string id)
    {
        await using var scope = f.Factory.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>().Processes.Where(p => p.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ExpiresAt, DateTime.UtcNow.AddSeconds(-1)));
    }

    private async Task<bool> ExpireAsync(string id)
    {
        await using var scope = f.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ExpirationService>().ExpireAsync(id, default);
    }

    private async Task<List<string?>> TypesAsync(string id) => (await f.EventsAsync(id)).Select(e => e.GetProperty("type").GetString()).ToList();

    private async Task WaitForEventAsync(string id, string type)
    {
        for (var i = 0; i < 150; i++) { if ((await TypesAsync(id)).Contains(type)) return; await Task.Delay(200); }
        throw new TimeoutException($"{type} not found in {id}: {string.Join(", ", await TypesAsync(id))}");
    }

    [Fact]
    public async Task A_process_not_signed_by_its_deadline_expires_is_cancelled_at_the_provider_and_notified()
    {
        var key = "exp-" + Guid.NewGuid().ToString("N")[..8];
        var id = await CreateAsync(Body(Signer(s => { s["email"] = "ana@example.com"; s["confirmation"] = new JsonArray("EMAIL"); }), f.DynamicCallback(key)));
        await f.WaitForStatusAsync(id, "SIGNATURE_IN_PROGRESS");
        (await ExpireAsync(id)).Should().BeFalse("the deadline has not passed");

        await PassDeadlineAsync(id);
        await using (var scope = f.Factory.Services.CreateAsyncScope())
            (await scope.ServiceProvider.GetRequiredService<ExpirationService>().FindDueAsync(default)).Should().Contain(id);
        (await ExpireAsync(id)).Should().BeTrue();
        (await ExpireAsync(id)).Should().BeFalse("it already expired");

        await f.WaitForStatusAsync(id, "EXPIRED");
        await WaitForEventAsync(id, "PROVIDER_CANCELLED");
        (await TypesAsync(id)).Count(t => t == "PROCESS_EXPIRED").Should().Be(1);
        await f.WaitForDeliveriesAsync(id, d => d.Any(x => x.GetProperty("eventType").GetString() == "SIGNATURE_PROCESS.EXPIRED" && x.GetProperty("status").GetString() == "DELIVERED"));
    }

    [Fact]
    public async Task A_document_already_signed_at_the_provider_completes_instead_of_expiring()
    {
        var id = await f.SeedAsync(); // the provider finished 30 s ago and we never asked
        await PassDeadlineAsync(id);
        (await ExpireAsync(id)).Should().BeFalse();
        await f.WaitForStatusAsync(id, "COMPLETED");
        (await TypesAsync(id)).Should().NotContain("PROCESS_EXPIRED");
    }

    [Fact]
    public async Task The_deadline_can_be_informed_and_defaults_to_thirty_days()
    {
        var at = DateTime.UtcNow.AddDays(3);
        var own = await CreateAsync(Body(o => o["expiresAt"] = at.ToString("yyyy-MM-ddTHH:mm:ssZ")));
        (await (await f.Client.GetAsync($"/v1/signature-processes/{own}")).JsonAsync()).GetProperty("expiresAt").GetDateTime().Should().BeCloseTo(at, TimeSpan.FromSeconds(2));
        var standard = await CreateAsync(Body(_ => { }));
        (await (await f.Client.GetAsync($"/v1/signature-processes/{standard}")).JsonAsync()).GetProperty("expiresAt").GetDateTime()
            .Should().BeCloseTo(DateTime.UtcNow.AddDays(30), TimeSpan.FromMinutes(1));

        await RefusedAsync(Body(o => o["expiresAt"] = DateTime.UtcNow.AddMinutes(-1).ToString("yyyy-MM-ddTHH:mm:ssZ")), "expiresAt");
        await RefusedAsync(Body(o => o["expiresAt"] = DateTime.UtcNow.AddDays(400).ToString("yyyy-MM-ddTHH:mm:ssZ")), "expiresAt");
        await RefusedAsync(Body(o => o["expiresAt"] = "2027-01-31T18:00:00"), "expiresAt");
    }

    [Fact]
    public async Task The_document_waits_for_the_identity_of_the_signer_and_continues_when_it_is_approved()
    {
        var session = await f.CreateSessionAsync(WithSelfie);
        var id = await CreateAsync(Body(Signer(s => s["proofingSessionId"] = session)));
        await WaitForEventAsync(id, "IDENTITY_PENDING");
        await Task.Delay(2500); // longer than the first re-checks
        (await f.WaitForStatusAsync(id, "VALIDATING", 1)).GetProperty("businessStatus").GetString().Should().Be("VALIDATING");
        (await TypesAsync(id)).Should().NotContain("PROVIDER_ACCEPTED");

        (await f.SelfieAsync(session)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await f.WaitForStatusAsync(id, "COMPLETED");
        var types = await TypesAsync(id);
        types.Should().ContainInOrder("IDENTITY_PENDING", "IDENTITY_APPROVED", "PROVIDER_ACCEPTED");
        types.Count(t => t == "IDENTITY_PENDING").Should().Be(1);
        var signer = (await (await f.Client.GetAsync($"/v1/signature-processes/{id}")).JsonAsync()).GetProperty("signers")[0];
        (signer.GetProperty("proofingSessionId").GetString(), signer.GetProperty("proofingResult").GetString()).Should().Be((session, "APPROVED"));
    }

    [Fact]
    public async Task A_refused_identity_rejects_the_process_before_anything_reaches_the_provider()
    {
        var key = "rej-" + Guid.NewGuid().ToString("N")[..8];
        var session = await f.CreateSessionAsync(WithSelfie);
        var id = await CreateAsync(Body(Signer(s => s["proofingSessionId"] = session), f.DynamicCallback(key)));
        await WaitForEventAsync(id, "IDENTITY_PENDING");
        await f.SelfieAsync(session, "FAKE_SPOOF");
        (await f.WaitForResultAsync(session, "COMPLETED")).GetProperty("result").GetString().Should().Be("REJECTED");

        await f.WaitForStatusAsync(id, "REJECTED");
        (await TypesAsync(id)).Should().Contain("IDENTITY_REJECTED").And.NotContain("PROVIDER_ACCEPTED");
        await f.WaitForDeliveriesAsync(id, d => d.Any(x => x.GetProperty("eventType").GetString() == "SIGNATURE_PROCESS.REJECTED" && x.GetProperty("status").GetString() == "DELIVERED"));
        await RefusedAsync(Body(Signer(s => s["proofingSessionId"] = session)), "signers[0].proofingSessionId");
    }

    [Fact]
    public async Task Only_an_existing_session_of_the_same_person_and_client_is_accepted()
    {
        const string field = "signers[0].proofingSessionId";
        var session = await f.CreateSessionAsync(PersonData);
        await RefusedAsync(Body(Signer(s => s["proofingSessionId"] = "prf_unknown")), field);
        await RefusedAsync(Body(Signer(s => { s["proofingSessionId"] = session; s["document"] = "98765432100"; })), field);

        // The session exists, but was created by nobody that client-a can see.
        using var api = f.CreateAuthClient();
        var r = await api.SendAsync(Tokens.Req(HttpMethod.Post, "/v1/signature-processes", Tokens.Make("svc-a", ["client"], "client-a"),
            Body(Signer(s => s["proofingSessionId"] = session)), Guid.NewGuid().ToString()));
        r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await r.Content.ReadAsStringAsync()).Should().Contain("Unknown proofing session");
    }

    [Fact]
    public async Task Channels_without_a_delivery_service_are_refused_at_creation()
    {
        async Task<string> Post(Dictionary<string, string> settings, string channel)
        {
            using var api = f.CreateApiClient(settings);
            var r = await api.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/v1/signature-processes")
            {
                Headers = { { "Idempotency-Key", Guid.NewGuid().ToString() } },
                Content = new StringContent(Body(Signer(s => { s["email"] = "ana@example.com"; s["phone"] = "+5511999990000"; s["confirmation"] = new JsonArray(channel); })),
                    System.Text.Encoding.UTF8, "application/json")
            });
            return (int)r.StatusCode + " " + await r.Content.ReadAsStringAsync();
        }

        var none = new Dictionary<string, string> { ["Notifications:Simulated"] = "false" };
        var smtp = new Dictionary<string, string>(none) { ["Notifications:Email:Host"] = "smtp.example.com", ["Notifications:Email:From"] = "a@example.com" };
        (await Post(none, "EMAIL")).Should().StartWith("400").And.Contain("signers[0].confirmation");
        (await Post(smtp, "SMS")).Should().StartWith("400").And.Contain("SMS is not available");
        (await Post(smtp, "WHATSAPP")).Should().StartWith("400");
        (await Post(smtp, "EMAIL")).Should().StartWith("202");
    }
}
