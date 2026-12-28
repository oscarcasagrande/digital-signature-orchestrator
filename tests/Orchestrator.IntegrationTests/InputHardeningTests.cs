using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orchestrator.Application.Abstractions;
using Orchestrator.Domain.Entities;
using Orchestrator.Domain.StateMachines;
using Orchestrator.Infrastructure.Persistence;
using Xunit;

namespace Orchestrator.IntegrationTests;

/// <summary>Requests and data that used to answer 500, block a queue or cross the client boundary.</summary>
[Collection("integration")]
public class InputHardeningTests(TestFixture f)
{
    private const string Doc = "\"document\":{\"fileName\":\"c.pdf\",\"source\":{\"type\":\"URL\",\"url\":\"http://h/x\"}}";
    private const string Rest = "\"signers\":[{\"name\":\"A\",\"document\":\"12345678909\"}],\"signature\":{\"type\":\"SIMPLE\"}";

    [Theory]
    [InlineData("{\"externalId\":\"x\"," + Doc + "," + Rest + ",\"callback\":\"https://example.com/cb\"}", "callback")]
    [InlineData("{\"externalId\":\"x\"," + Doc + "," + Rest + ",\"callback\":{\"url\":\"https://example.com/a\",\"callbackId\":123}}", "callback.callbackId")]
    [InlineData("{\"externalId\":\"x\"," + Doc + "," + Rest + ",\"identityProofing\":\"FACE_MATCH\"}", "identityProofing")]
    [InlineData("{\"externalId\":\"x\"," + Doc + "," + Rest + ",\"identityProofing\":{\"validations\":\"FACE_MATCH\"}}", "identityProofing.validations")]
    [InlineData("{\"externalId\":\"x\",\"externalId\":\"y\"," + Doc + "," + Rest + "}", "body")]
    [InlineData("{\"externalId\":\"x\\u0000\"," + Doc + "," + Rest + "}", "body")]
    public async Task Malformed_creation_bodies_are_400(string body, string field)
    {
        var r = await f.CreateAsync(Guid.NewGuid().ToString(), body);
        r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").TryGetProperty(field, out _).Should().BeTrue();
    }

    [Fact]
    public async Task Too_long_file_name_is_400()
    {
        var r = await f.CreateAsync(Guid.NewGuid().ToString(), TestFixture.Payload().Replace("\"c.pdf\"", "\"" + new string('a', 301) + "\""));
        r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("/v1/signature-processes?page=2147483647")]
    [InlineData("/v1/dead-letters?page=2147483647&pageSize=200")]
    public async Task Huge_page_is_an_empty_page(string url) => (await f.Client.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.OK);

    [Fact]
    public async Task Long_proofing_idempotency_key_is_accepted_and_replayed()
    {
        var key = new string('k', 128);
        var body = ProofingApi.Body("LONG-KEY", "[{\"type\":\"PERSON_DATA\",\"required\":true}]");
        async Task<HttpResponseMessage> Post()
        {
            var m = new HttpRequestMessage(HttpMethod.Post, "/v1/proofing-sessions") { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
            m.Headers.Add("Idempotency-Key", key);
            return await f.Client.SendAsync(m);
        }
        (await Post()).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await Post()).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>Rows the database refuses must end in MANUAL_ACTION instead of being redelivered forever ahead of healthy work.</summary>
    [Fact]
    public async Task Data_the_database_rejects_does_not_starve_the_queue()
    {
        var bad = new List<string>();
        using (var scope = f.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
            var rec = scope.ServiceProvider.GetRequiredService<EventRecorder>();
            var now = DateTime.UtcNow;
            for (var i = 0; i < 12; i++) // more than the consumer prefetch
            {
                var id = Ids.New("sig");
                bad.Add(id);
                db.Processes.Add(new SignatureProcess
                {
                    Id = id, ExternalId = "POISON", SignatureType = "SIMPLE", CorrelationId = "c", CreatedAt = now, UpdatedAt = now,
                    RequestJson = TestFixture.Payload().Replace("\"c.pdf\"", "\"" + new string('a', 320) + "\"")
                });
                var op = new Operation { Id = Ids.New("op"), ProcessId = id, Type = OperationType.DOCUMENT_DOWNLOAD, MaxAttempts = 4, CreatedAt = now, UpdatedAt = now };
                db.Operations.Add(op);
                rec.EnqueueOperation(op, "c", null, now);
            }
            await db.SaveChangesAsync();
        }
        var healthy = await f.CreateProcessAsync();
        await f.WaitForStatusAsync(healthy, "COMPLETED", 30);

        foreach (var id in bad)
        {
            var ops = (await f.Client.GetFromJsonAsync<JsonElement>($"/v1/signature-processes/{id}/operations")).GetProperty("items");
            ops[0].GetProperty("status").GetString().Should().Be("FAILED");
            (await f.Client.GetFromJsonAsync<JsonElement>($"/v1/signature-processes/{id}/status")).GetProperty("operationalStatus").GetString().Should().Be("MANUAL_ACTION");
        }
    }

    [Fact]
    public async Task Url_casing_and_encoding_do_not_cross_the_client_boundary()
    {
        using var api = f.CreateAuthClient();
        string a = Tokens.Make("svc-a", ["client"], "client-a"), b = Tokens.Make("svc-b", ["client"], "client-b");
        var created = await api.SendAsync(Tokens.Req(HttpMethod.Post, "/v1/signature-processes", a, TestFixture.Payload("CASE"), Guid.NewGuid().ToString()));
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("processId").GetString();

        foreach (var root in new[] { "/v1/signature-processes/", "/V1/Signature-Processes/", "/v1/signature%2Dprocesses/" })
        {
            foreach (var suffix in new[] { "", "/", "/status", "/operations", "/events", "/artifacts", "/callbacks", "/reconciliations", "/provider" })
                (await api.SendAsync(Tokens.Req(HttpMethod.Get, root + id + suffix, b))).StatusCode.Should().Be(HttpStatusCode.NotFound, root + suffix);
            foreach (var action in new[] { "/cancel", "/retry", "/reconcile", "/download-link" })
                (await api.SendAsync(Tokens.Req(HttpMethod.Post, root + id + action, b, "{}"))).StatusCode.Should().Be(HttpStatusCode.NotFound, root + action);
            (await api.SendAsync(Tokens.Req(HttpMethod.Get, root + id, a))).StatusCode.Should().Be(HttpStatusCode.OK);
        }
    }
}
