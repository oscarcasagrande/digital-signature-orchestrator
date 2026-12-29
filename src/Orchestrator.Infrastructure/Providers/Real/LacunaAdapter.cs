using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Orchestrator.Application.Abstractions;
using Orchestrator.Application.Providers;
using Orchestrator.Domain.Entities;

namespace Orchestrator.Infrastructure.Providers.Real;

/// <summary>
/// Lacuna Signer REST adapter (demo environment by default; API key in <c>X-Api-Key</c>). The document is uploaded and a signature
/// flow is created with one "Signer" action per signer (order = signer order, parallel when none). The Signer API creates a flow
/// that starts immediately, so the whole creation happens in <see cref="SendDocumentAsync"/>; <see cref="CreateProcessAsync"/> only
/// registers the process. Contract: https://signer-lac.azurewebsites.net/swagger (DocumentStatus, ActionStatus, WebhookTypes).
/// </summary>
public sealed class LacunaAdapter(IOrchestratorDb db, IHttpClientFactory http, LacunaOptions options, OriginalDocumentReader documents, IClock clock) : IProviderAdapter
{
    public string Code => ProviderCodes.Lacuna;
    public Task<bool> SupportsPerSignerReleaseAsync(string externalReference, CancellationToken ct) => Task.FromResult(false);
    public Task AddSignerAsync(string externalReference, ProviderSigner signer, CancellationToken ct) => Task.CompletedTask;
    public Task ReleaseSignerAsync(string externalReference, int position, CancellationToken ct) => Task.CompletedTask;

    private void RequireCredentials()
    {
        if (options.Missing().Count > 0)
            throw new ProviderException("Lacuna is selected but credentials are missing: " + string.Join(", ", options.Missing()), transient: false);
    }

    private async Task<HttpResponseMessage> CallAsync(HttpMethod method, string path, string what, HttpContent? content, CancellationToken ct)
    {
        RequireCredentials();
        var req = new HttpRequestMessage(method, options.BaseUri + path) { Content = content };
        req.Headers.Add("X-Api-Key", options.ApiKey);
        return await ProviderHttp.SendAsync(http.CreateClient("lacuna"), req, what, ct);
    }

    private async Task<ProviderProcess> LoadAsync(string reference, CancellationToken ct) =>
        await db.ProviderProcesses.FirstOrDefaultAsync(x => x.ExternalReference == reference, ct)
        ?? throw new ProviderException($"Provider process not found for reference {reference}");

    private sealed record Meta(string? DocumentId, int Signers, List<SignerInfo> People);
    private sealed record SignerInfo(int Position, string Name, string? Email, string? Document, int? Order, string? SignatureType = null);
    private const string TagLabel = "orchestratorRef";

    private static Meta ReadMeta(ProviderProcess pp) => JsonSerializer.Deserialize<Meta>(pp.MetadataJson, JsonOpts)!;
    private static readonly JsonSerializerOptions JsonOpts = new() { PropertyNameCaseInsensitive = true };

    public Task<ProviderProcessInfo> CreateProcessAsync(CreateProviderProcessRequest r, CancellationToken ct)
    {
        RequireCredentials();
        var existing = db.ProviderProcesses.FirstOrDefault(x => x.ExternalReference == r.ExternalReference);
        if (existing is not null) return Task.FromResult(new ProviderProcessInfo(existing.ProviderProcessId, existing.NormalizedStatus, existing.MetadataJson));
        var noEmail = r.Signers.Where(s => string.IsNullOrWhiteSpace(s.Email)).Select(s => s.Position + 1).ToList();
        if (noEmail.Count > 0)
            throw new ProviderException("Lacuna needs an e-mail for every signer (missing for signer " + string.Join(", ", noEmail) + ")", transient: false);

        var meta = new Meta(null, r.Signers.Count, r.Signers.Select(s => new SignerInfo(s.Position, s.Name, s.Email, s.Document, s.Order, s.SignatureType)).ToList());
        var pp = new ProviderProcess
        {
            ProcessId = r.ExternalReference, ProviderCode = Code, ExternalReference = r.ExternalReference,
            ProviderProcessId = "pending:" + r.ExternalReference, NormalizedStatus = ProviderStatuses.Pending,
            MetadataJson = JsonSerializer.Serialize(meta), UpdatedAt = clock.UtcNow
        };
        db.ProviderProcesses.Add(pp);
        return Task.FromResult(new ProviderProcessInfo(pp.ProviderProcessId, pp.NormalizedStatus, pp.MetadataJson));
    }

    public async Task SendDocumentAsync(string externalReference, string fileName, CancellationToken ct)
    {
        var pp = await LoadAsync(externalReference, ct);
        var meta = ReadMeta(pp);
        if (meta.DocumentId is not null) return; // idempotent

        // A previous attempt may have created the document and failed before saving: creating again would notify every signer twice.
        var documentId = await FindByReferenceAsync(externalReference, ct) ?? await CreateDocumentAsync(externalReference, fileName, meta, ct);
        pp.ProviderProcessId = documentId;
        pp.MetadataJson = JsonSerializer.Serialize(meta with { DocumentId = documentId });
        pp.UpdatedAt = clock.UtcNow;
    }

    private async Task<string?> FindByReferenceAsync(string reference, CancellationToken ct)
    {
        using var res = await CallAsync(HttpMethod.Get, $"/api/documents?Tags={Uri.EscapeDataString(TagLabel + "|" + reference)}&Limit=10", "Lacuna find document", null, ct);
        var items = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))?["items"] as JsonArray;
        return items?.FirstOrDefault(d => d?["tags"] is JsonArray tags && tags.Any(t => Str(t?["label"]) == TagLabel && Str(t?["value"]) == reference)) is { } found
            ? Str(found["id"]) : null;
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private async Task<string> CreateDocumentAsync(string externalReference, string fileName, Meta meta, CancellationToken ct)
    {
        var doc = await documents.ReadAsync(externalReference, ct);
        using var up = await CallAsync(HttpMethod.Post, "/api/uploads/bytes", "Lacuna upload",
            ProviderHttp.Json(new JsonObject { ["bytes"] = Convert.ToBase64String(doc.Content) }.ToJsonString()), ct);
        var uploadId = JsonNode.Parse(await up.Content.ReadAsStringAsync(ct))?["id"]?.GetValue<string>()
                       ?? throw new ProviderException("Lacuna returned no upload id", transient: false);

        var body = new JsonObject
        {
            ["files"] = new JsonArray(new JsonObject { ["displayName"] = fileName, ["id"] = uploadId, ["name"] = fileName, ["contentType"] = doc.ContentType }),
            ["description"] = "orchestrator:" + externalReference,
            ["tags"] = new JsonArray(new JsonObject { ["label"] = TagLabel, ["value"] = externalReference }),
            ["flowActions"] = new JsonArray(meta.People.Select(s => (JsonNode)new JsonObject
            {
                ["type"] = "Signer",
                ["step"] = s.Order ?? 1,
                ["user"] = new JsonObject { ["name"] = s.Name, ["identifier"] = s.Document, ["email"] = s.Email },
                // A qualified signature needs an ICP-Brasil certificate, so the electronic option must not be offered.
                ["allowElectronicSignature"] = !string.Equals(s.SignatureType, "QUALIFIED", StringComparison.OrdinalIgnoreCase)
            }).ToArray())
        };
        using var res = await CallAsync(HttpMethod.Post, "/api/documents", "Lacuna create document", ProviderHttp.Json(body.ToJsonString()), ct);
        var parsed = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
        return (parsed is JsonArray a ? a.FirstOrDefault() : parsed)?["documentId"]?.GetValue<string>()
               ?? throw new ProviderException("Lacuna returned no documentId", transient: false);
    }

    public async Task<ProviderStatusResult> GetStatusAsync(string externalReference, CancellationToken ct)
    {
        var pp = await LoadAsync(externalReference, ct);
        var meta = ReadMeta(pp);
        if (meta.DocumentId is null) return new ProviderStatusResult(ProviderStatuses.Pending, [], pp.MetadataJson);

        using var res = await CallAsync(HttpMethod.Get, $"/api/documents/{meta.DocumentId}", "Lacuna get document", null, ct);
        var json = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
        var status = json?["status"]?.GetValue<string>() ?? "";
        var actions = json?["flowActions"]?.AsArray().ToList() ?? [];
        var signed = SignedPositions(meta, actions);

        var normalized = status switch
        {
            "Concluded" => ProviderStatuses.Signed,
            "Canceled" => ProviderStatuses.Cancelled,
            "Refused" => ProviderStatuses.Rejected,
            "Expired" => ProviderStatuses.Expired,
            // Pending, Paused and FlowConcluded (every action done, final document still being produced)
            _ when signed.Count > 0 => ProviderStatuses.PartiallySigned,
            _ => ProviderStatuses.Pending
        };
        if (normalized == ProviderStatuses.Signed) signed = meta.People.Select(p => p.Position).Order().ToList();
        if (normalized is ProviderStatuses.Rejected or ProviderStatuses.Cancelled or ProviderStatuses.Expired) signed = [];

        pp.NormalizedStatus = normalized;
        pp.UpdatedAt = clock.UtcNow;
        return new ProviderStatusResult(normalized, signed.Order().ToList(), pp.MetadataJson);
    }

    /// <summary>The API does not promise the order of flowActions: each one is matched to its signer by document and e-mail.</summary>
    private static List<int> SignedPositions(Meta meta, List<JsonNode?> actions)
    {
        static string Digits(string? s) => new((s ?? "").Where(char.IsAsciiDigit).ToArray());
        var pending = meta.People.OrderBy(p => p.Order ?? 1).ThenBy(p => p.Position).ToList();
        var signed = new List<int>();
        foreach (var a in actions.OrderBy(a => a?["step"] is JsonValue v && v.TryGetValue<int>(out var step) ? step : 1))
        {
            var (email, document) = (Str(a?["user"]?["email"]), Digits(Str(a?["user"]?["identifier"])));
            var person = pending.FirstOrDefault(p => string.Equals(p.Email, email, StringComparison.OrdinalIgnoreCase) && Digits(p.Document) == document)
                         ?? pending.FirstOrDefault(p => document.Length > 0 && Digits(p.Document) == document)
                         ?? pending.FirstOrDefault(p => string.Equals(p.Email, email, StringComparison.OrdinalIgnoreCase));
            if (person is null) continue;
            pending.Remove(person);
            if (Str(a?["status"]) == "Completed") signed.Add(person.Position);
        }
        return signed;
    }

    /// <summary>Non-PDF documents are signed as CAdES: the result is a .p7s, not a PDF.</summary>
    private static string Extension(string mediaType) => mediaType.Contains("pkcs7", StringComparison.OrdinalIgnoreCase) ? ".p7s" : ".pdf";

    public async Task CancelAsync(string externalReference, CancellationToken ct)
    {
        var pp = await db.ProviderProcesses.FirstOrDefaultAsync(x => x.ExternalReference == externalReference, ct);
        if (pp is null) return;
        var meta = ReadMeta(pp);
        if (pp.NormalizedStatus == ProviderStatuses.Signed || meta.DocumentId is not null && pp.NormalizedStatus == ProviderStatuses.Cancelled) return;
        // No id recorded does not mean no document: a send running at the same time may have created it.
        if ((meta.DocumentId ?? await FindByReferenceAsync(externalReference, ct)) is { } documentId)
        {
            using var _ = await CallAsync(HttpMethod.Post, $"/api/documents/{documentId}/cancellation",
                "Lacuna cancel document", ProviderHttp.Json("""{"reason":"Cancelled by the orchestrator"}"""), ct);
            pp.ProviderProcessId = documentId;
            pp.MetadataJson = JsonSerializer.Serialize(meta with { DocumentId = documentId });
        }
        pp.NormalizedStatus = ProviderStatuses.Cancelled;
        pp.UpdatedAt = clock.UtcNow;
    }

    public async Task<ProviderFile> DownloadSignedDocumentAsync(string externalReference, byte[] originalContent, string originalContentType, CancellationToken ct)
    {
        var pp = await LoadAsync(externalReference, ct);
        if (pp.NormalizedStatus != ProviderStatuses.Signed)
            throw new ProviderException($"Document is not signed yet (status {pp.NormalizedStatus})", transient: true);
        using var res = await CallAsync(HttpMethod.Get, $"/api/documents/{ReadMeta(pp).DocumentId}/content?type=Signatures", "Lacuna download signed document", null, ct);
        var type = res.Content.Headers.ContentType?.MediaType ?? originalContentType;
        return new ProviderFile(await res.Content.ReadAsByteArrayAsync(ct), type, "signed-" + externalReference + Extension(type));
    }

    public async Task<ProviderFile> DownloadEvidenceAsync(string externalReference, CancellationToken ct)
    {
        var pp = await LoadAsync(externalReference, ct);
        using var res = await CallAsync(HttpMethod.Get, $"/api/documents/{ReadMeta(pp).DocumentId}/content?type=PrinterFriendlyVersion", "Lacuna download evidence", null, ct);
        return new ProviderFile(await res.Content.ReadAsByteArrayAsync(ct), res.Content.Headers.ContentType?.MediaType ?? "application/pdf", "signature-report-" + externalReference + ".pdf");
    }
}

/// <summary>
/// Lacuna webhook. Signer does not sign the body: it sends the token registered in the organization in <c>Authorization: Bearer</c>,
/// <c>Authorization: Basic</c> or <c>X-Api-Key</c>. Payload: <c>{ type, data: { id }, eventId }</c>.
/// </summary>
public sealed class LacunaWebhookHandler(LacunaOptions options) : IProviderWebhookHandler
{
    public string ProviderCode => ProviderCodes.Lacuna;

    public ProviderWebhookResult Verify(IReadOnlyDictionary<string, string> headers, byte[] body)
    {
        if (string.IsNullOrEmpty(options.WebhookSecret)) return new(false, null, null);
        string Header(string name) => headers.FirstOrDefault(h => h.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value ?? "";
        var authorization = Header("Authorization");
        var given = authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? authorization[7..].Trim()
            : authorization.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase) ? authorization[6..].Trim() : Header("X-Api-Key");
        var ok = CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)), SHA256.HashData(Encoding.UTF8.GetBytes(options.WebhookSecret)));
        if (!ok) return new(false, null, null);
        try
        {
            var json = JsonNode.Parse(body);
            return new(true, json?["data"]?["id"]?.GetValue<string>(), json?["type"]?.GetValue<string>());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return new(true, null, null); } // authentic, but not an event we know
    }
}
