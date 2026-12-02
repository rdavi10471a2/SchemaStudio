using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure.Core;
using Azure.Identity;

namespace PipelineManagerV2.Services;

/// <summary>
/// Minimal Fabric REST client for the notebook lifecycle: find a notebook by name, create one, and overwrite its
/// definition with a Jupyter .ipynb payload. Authenticates INTERACTIVELY (attended desktop sign-in) for the
/// <c>https://api.fabric.microsoft.com/.default</c> scope -- this uses the signed-in USER's permissions, which sidesteps
/// the "service principals can use Fabric APIs" tenant setting that blocks the unattended pipeline path.
/// Only the <c>notebook-content.ipynb</c> part is sent (no <c>.platform</c>, <c>updateMetadata</c> omitted) so the
/// notebook's attached default lakehouse is never touched -- the one update known to return 202 and never complete.
/// </summary>
public sealed class FabricNotebookClient
{
    private const string FabricBase = "https://api.fabric.microsoft.com/v1";
    private const string Scope = "https://api.fabric.microsoft.com/.default";

    private static readonly HttpClient Http = new();
    private readonly InteractiveBrowserCredential _credential;
    private AuthenticationRecord? _record;

    // The signed-in account record (account metadata, NOT a secret) persisted so the sign-in survives app restarts silently —
    // paired with the OS-protected token cache below, a returning user is signed in with no prompt.
    private static string RecordPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PipelineManagerV2", "fabric-auth.bin");

    /// <param name="clientId">Public app id for the interactive sign-in (blank = Azure.Identity default).</param>
    /// <param name="tenantId">Optional tenant GUID (blank = the credential's home tenant).</param>
    public FabricNotebookClient(string? clientId, string? tenantId)
    {
        var options = new InteractiveBrowserCredentialOptions
        {
            // Persist the token cache (OS-protected) so the interactive sign-in is reused across app restarts and every
            // table's existence check — the user signs in once, not again per check.
            TokenCachePersistenceOptions = new TokenCachePersistenceOptions { Name = "PipelineManagerV2.Fabric" }
        };
        if (!string.IsNullOrWhiteSpace(clientId)) options.ClientId = clientId;
        if (!string.IsNullOrWhiteSpace(tenantId)) options.TenantId = tenantId;
        _record = TryLoadRecord();
        if (_record is not null) options.AuthenticationRecord = _record;   // correlate the cached account → silent across restarts
        _credential = new InteractiveBrowserCredential(options);
    }

    /// <summary>Primes the Fabric sign-in ONCE so every later REST call is silent. With no saved account this triggers the
    /// interactive browser sign-in and persists the account; with a saved account it warms the token cache silently (no
    /// prompt). Call it once after the main screen loads — never lazily per node-click.</summary>
    public async Task PrimeAsync(CancellationToken ct = default)
    {
        if (_record is null)
        {
            _record = await _credential.AuthenticateAsync(new TokenRequestContext(new[] { Scope }), ct).ConfigureAwait(false);
            TrySaveRecord(_record);
        }
        else
        {
            await _credential.GetTokenAsync(new TokenRequestContext(new[] { Scope }), ct).ConfigureAwait(false);
        }
    }

    private static AuthenticationRecord? TryLoadRecord()
    {
        try
        {
            if (!System.IO.File.Exists(RecordPath)) return null;
            using var fs = System.IO.File.OpenRead(RecordPath);
            return AuthenticationRecord.Deserialize(fs);
        }
        catch { return null; }
    }

    private static void TrySaveRecord(AuthenticationRecord record)
    {
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(RecordPath)!);
            using var fs = System.IO.File.Create(RecordPath);
            record.Serialize(fs);
        }
        catch { /* best-effort; a failure just means the next launch re-prompts */ }
    }

    private async Task<HttpRequestMessage> NewRequestAsync(HttpMethod method, string url, CancellationToken ct)
    {
        var token = await _credential.GetTokenAsync(new TokenRequestContext(new[] { Scope }), ct).ConfigureAwait(false);
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
        return req;
    }

    /// <summary>Returns the GUID of the notebook whose displayName equals <paramref name="displayName"/>
    /// (case-insensitive), or null if none exists. Pages through continuation tokens.</summary>
    public async Task<string?> FindNotebookIdByNameAsync(string workspaceId, string displayName, CancellationToken ct = default)
    {
        string? continuation = null;
        do
        {
            var url = $"{FabricBase}/workspaces/{workspaceId}/notebooks";
            if (continuation is not null) url += "?continuationToken=" + Uri.EscapeDataString(continuation);

            using var req = await NewRequestAsync(HttpMethod.Get, url, ct).ConfigureAwait(false);
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"List notebooks failed ({(int)resp.StatusCode}): {body}");

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("value", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var name = item.TryGetProperty("displayName", out var n) ? n.GetString() : null;
                    if (string.Equals(name, displayName, StringComparison.OrdinalIgnoreCase))
                        return item.TryGetProperty("id", out var id) ? id.GetString() : null;
                }
            }
            continuation = doc.RootElement.TryGetProperty("continuationToken", out var ctk) ? ctk.GetString() : null;
        } while (!string.IsNullOrEmpty(continuation));

        return null;
    }

    /// <summary>Returns the GUIDs of ALL notebooks whose displayName equals <paramref name="displayName"/> (case-insensitive).
    /// Normally one; MORE THAN ONE means duplicates exist (e.g. an API-created notebook colliding with a UI one), which is why
    /// a deploy can land in a different item than the one you actually run. Pages through continuation tokens.</summary>
    public async Task<IReadOnlyList<string>> ListNotebookIdsByNameAsync(string workspaceId, string displayName, CancellationToken ct = default)
    {
        var ids = new List<string>();
        string? continuation = null;
        do
        {
            var url = $"{FabricBase}/workspaces/{workspaceId}/notebooks";
            if (continuation is not null) url += "?continuationToken=" + Uri.EscapeDataString(continuation);

            using var req = await NewRequestAsync(HttpMethod.Get, url, ct).ConfigureAwait(false);
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"List notebooks failed ({(int)resp.StatusCode}): {body}");

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("value", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var name = item.TryGetProperty("displayName", out var n) ? n.GetString() : null;
                    if (string.Equals(name, displayName, StringComparison.OrdinalIgnoreCase)
                        && item.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } gid)
                        ids.Add(gid);
                }
            }
            continuation = doc.RootElement.TryGetProperty("continuationToken", out var ctk) ? ctk.GetString() : null;
        } while (!string.IsNullOrEmpty(continuation));

        return ids;
    }

    /// <summary>Creates an empty notebook with the given displayName and returns its GUID.</summary>
    public async Task<string> CreateNotebookAsync(string workspaceId, string displayName, CancellationToken ct = default)
    {
        var url = $"{FabricBase}/workspaces/{workspaceId}/notebooks";
        using var req = await NewRequestAsync(HttpMethod.Post, url, ct).ConfigureAwait(false);
        req.Content = new StringContent(JsonSerializer.Serialize(new { displayName }), Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (resp.StatusCode == HttpStatusCode.Accepted)
        {
            var resultJson = await PollOperationAsync(resp, ct, fetchResult: true).ConfigureAwait(false);
            return ReadId(resultJson);
        }
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Create notebook failed ({(int)resp.StatusCode}): {body}");
        return ReadId(body);
    }

    /// <summary>Deletes the notebook item from the workspace. No-ops if it's already gone (404). Fabric keeps it in the
    /// workspace recycle bin for a few days, so this is recoverable.</summary>
    public async Task DeleteNotebookAsync(string workspaceId, string notebookId, CancellationToken ct = default)
    {
        var url = $"{FabricBase}/workspaces/{workspaceId}/notebooks/{notebookId}";
        using var req = await NewRequestAsync(HttpMethod.Delete, url, ct).ConfigureAwait(false);
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Accepted)
        {
            await PollOperationAsync(resp, ct, fetchResult: false).ConfigureAwait(false);
            return;
        }
        if (resp.StatusCode == HttpStatusCode.NotFound) return;   // already deleted — treat as success
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            throw new InvalidOperationException($"Delete notebook failed ({(int)resp.StatusCode}): {body}");
        }
    }

    /// <summary>Overwrites the notebook's definition with the given Jupyter .ipynb JSON (content part only).</summary>
    public async Task UpdateDefinitionAsync(string workspaceId, string notebookId, string ipynbJson, CancellationToken ct = default)
    {
        var url = $"{FabricBase}/workspaces/{workspaceId}/notebooks/{notebookId}/updateDefinition";
        var payload = new
        {
            definition = new
            {
                format = "ipynb",
                parts = new[]
                {
                    new
                    {
                        path = "notebook-content.ipynb",
                        payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(ipynbJson)),
                        payloadType = "InlineBase64"
                    }
                }
            }
        };

        using var req = await NewRequestAsync(HttpMethod.Post, url, ct).ConfigureAwait(false);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        if (resp.StatusCode == HttpStatusCode.Accepted)
        {
            await PollOperationAsync(resp, ct, fetchResult: false).ConfigureAwait(false);
            return;
        }
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"Update notebook definition failed ({(int)resp.StatusCode}): {body}");
    }

    /// <summary>Fetches the notebook's current definition and returns the decoded notebook-content.ipynb JSON.</summary>
    public async Task<string> GetDefinitionAsync(string workspaceId, string notebookId, CancellationToken ct = default)
    {
        var url = $"{FabricBase}/workspaces/{workspaceId}/notebooks/{notebookId}/getDefinition?format=ipynb";
        using var req = await NewRequestAsync(HttpMethod.Post, url, ct).ConfigureAwait(false);
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        string definitionJson;
        if (resp.StatusCode == HttpStatusCode.Accepted)
            definitionJson = await PollOperationAsync(resp, ct, fetchResult: true).ConfigureAwait(false);
        else if (resp.IsSuccessStatusCode)
            definitionJson = body;
        else
            throw new InvalidOperationException($"Get notebook definition failed ({(int)resp.StatusCode}): {body}");

        using var doc = JsonDocument.Parse(definitionJson);
        if (!doc.RootElement.TryGetProperty("definition", out var def) ||
            !def.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Notebook definition response had no definition parts.");

        foreach (var part in parts.EnumerateArray())
        {
            var path = part.TryGetProperty("path", out var p) ? p.GetString() : null;
            if (!string.Equals(path, "notebook-content.ipynb", StringComparison.OrdinalIgnoreCase))
                continue;
            var payload = part.TryGetProperty("payload", out var pl) ? pl.GetString() : null;
            if (string.IsNullOrEmpty(payload))
                throw new InvalidOperationException("Notebook content part had no payload.");
            return Encoding.UTF8.GetString(Convert.FromBase64String(payload));
        }
        throw new InvalidOperationException("Notebook definition had no notebook-content.ipynb part.");
    }

    /// <summary>Returns the workspace's display name for the given id, or null if it doesn't resolve (bad id / no access).
    /// Used to show the operator the NAME behind a stored GUID so a target can be verified without memorizing GUIDs.</summary>
    public async Task<string?> GetWorkspaceDisplayNameAsync(string workspaceId, CancellationToken ct = default)
    {
        using var req = await NewRequestAsync(HttpMethod.Get, $"{FabricBase}/workspaces/{workspaceId}", ct).ConfigureAwait(false);
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("displayName", out var n) ? n.GetString() : null;
    }

    /// <summary>Returns the display name of the item (lakehouse / warehouse / etc.) with the given id in the workspace, or
    /// null if it doesn't resolve. Resolves ANY Fabric item id to its name for in-app verification.</summary>
    public async Task<string?> GetItemDisplayNameAsync(string workspaceId, string itemId, CancellationToken ct = default)
    {
        using var req = await NewRequestAsync(HttpMethod.Get, $"{FabricBase}/workspaces/{workspaceId}/items/{itemId}", ct).ConfigureAwait(false);
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.TryGetProperty("displayName", out var n) ? n.GetString() : null;
    }

    /// <summary>Returns the warehouse's REAL SQL endpoint host (properties.connectionString / connectionInfo) for the given
    /// id, or null if it doesn't resolve. Used to verify the stored WarehouseEndpoint against the actual warehouse, since the
    /// endpoint is a free-text field that can drift out of sync with the warehouse artifactId.</summary>
    public async Task<string?> GetWarehouseEndpointAsync(string workspaceId, string warehouseId, CancellationToken ct = default)
    {
        using var req = await NewRequestAsync(HttpMethod.Get, $"{FabricBase}/workspaces/{workspaceId}/warehouses/{warehouseId}", ct).ConfigureAwait(false);
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("properties", out var props))
        {
            if (props.TryGetProperty("connectionString", out var cs) && cs.GetString() is { Length: > 0 } s) return s;
            if (props.TryGetProperty("connectionInfo", out var ci) && ci.GetString() is { Length: > 0 } s2) return s2;
        }
        return null;
    }

    /// <summary>Returns the SQL analytics endpoint HOST (properties.sqlEndpointProperties.connectionString) of the lakehouse
    /// with the given id, or null if it doesn't resolve / isn't provisioned yet. This is the read-only T-SQL endpoint over the
    /// lakehouse's Delta tables, served by the OneLake mirror -- so it can lag a table that was just written by the notebook.</summary>
    public async Task<string?> GetLakehouseSqlEndpointAsync(string workspaceId, string lakehouseId, CancellationToken ct = default)
    {
        using var req = await NewRequestAsync(HttpMethod.Get, $"{FabricBase}/workspaces/{workspaceId}/lakehouses/{lakehouseId}", ct).ConfigureAwait(false);
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("properties", out var props)
            && props.TryGetProperty("sqlEndpointProperties", out var sep)
            && sep.TryGetProperty("connectionString", out var cs)
            && cs.GetString() is { Length: > 0 } host)
            return host;
        return null;
    }

    /// <summary>Acquires an Azure SQL access token (scope https://database.windows.net/.default) for the SIGNED-IN user, to
    /// authenticate a SqlConnection to a Fabric SQL analytics endpoint. Reuses the same cached interactive sign-in as the
    /// Fabric API calls (the first use may trigger a one-time incremental consent for the database resource).</summary>
    public async Task<string> GetDatabaseTokenAsync(CancellationToken ct = default)
    {
        var token = await _credential.GetTokenAsync(
            new TokenRequestContext(new[] { "https://database.windows.net/.default" }), ct).ConfigureAwait(false);
        return token.Token;
    }

    /// <summary>Lists the Delta table NAMES in ONE schema of a (schema-enabled) lakehouse via the OneLake table API
    /// (Unity-Catalog-compatible, read-only metadata). Authenticates with the AZURE STORAGE audience — a DIFFERENT scope than
    /// the Fabric API token the rest of this client uses (the first call may trigger a one-time storage consent). The OneLake
    /// path uses display names, so this resolves the workspace + lakehouse names from their ids, pages through
    /// next_page_token, and returns the bare table names in that schema (e.g. ["COEMP","COBRN"]). Used to check lakehouse
    /// bronze/silver existence, which the Fabric Lakehouse "List Tables" API refuses (HTTP 400) on a schema-enabled lakehouse.</summary>
    public async Task<IReadOnlyList<string>> ListLakehouseTableNamesAsync(string workspaceId, string lakehouseId, string schema, CancellationToken ct = default)
    {
        const string storageScope = "https://storage.azure.com/.default";
        var workspaceName = await GetWorkspaceDisplayNameAsync(workspaceId, ct).ConfigureAwait(false);
        var lakehouseName = await GetItemDisplayNameAsync(workspaceId, lakehouseId, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(workspaceName) || string.IsNullOrWhiteSpace(lakehouseName))
            throw new InvalidOperationException("Could not resolve the workspace/lakehouse name for the OneLake table API.");

        var catalog = Uri.EscapeDataString(lakehouseName + ".Lakehouse");
        var baseUrl = $"https://onelake.table.fabric.microsoft.com/delta/{Uri.EscapeDataString(workspaceName)}/{Uri.EscapeDataString(lakehouseName)}.Lakehouse"
            + $"/api/2.1/unity-catalog/tables?catalog_name={catalog}&schema_name={Uri.EscapeDataString(schema)}";

        var names = new List<string>();
        string? pageToken = null;
        do
        {
            var url = pageToken is null ? baseUrl : baseUrl + "&page_token=" + Uri.EscapeDataString(pageToken);
            var token = await _credential.GetTokenAsync(new TokenRequestContext(new[] { storageScope }), ct).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"OneLake list tables failed ({(int)resp.StatusCode}): {body}");

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("tables", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in arr.EnumerateArray())
                    if (t.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } nm)
                        names.Add(nm);
            }
            pageToken = doc.RootElement.TryGetProperty("next_page_token", out var npt) ? npt.GetString() : null;
        } while (!string.IsNullOrEmpty(pageToken));

        return names;
    }

    /// <summary>Returns the GUID of the workspace whose displayName equals <paramref name="displayName"/> (case-insensitive),
    /// or null. Pages through continuation tokens. Lets the operator type a workspace NAME and resolve its id.</summary>
    public async Task<string?> FindWorkspaceIdByNameAsync(string displayName, CancellationToken ct = default) =>
        await FindByNameAsync($"{FabricBase}/workspaces", displayName, ct).ConfigureAwait(false);

    /// <summary>Returns the GUID of the lakehouse named <paramref name="displayName"/> in the workspace, or null.</summary>
    public async Task<string?> FindLakehouseIdByNameAsync(string workspaceId, string displayName, CancellationToken ct = default) =>
        await FindByNameAsync($"{FabricBase}/workspaces/{workspaceId}/lakehouses", displayName, ct).ConfigureAwait(false);

    /// <summary>Returns the GUID of the warehouse named <paramref name="displayName"/> in the workspace, or null. Pair with
    /// <see cref="GetWarehouseEndpointAsync"/> to also get its endpoint.</summary>
    public async Task<string?> FindWarehouseIdByNameAsync(string workspaceId, string displayName, CancellationToken ct = default) =>
        await FindByNameAsync($"{FabricBase}/workspaces/{workspaceId}/warehouses", displayName, ct).ConfigureAwait(false);

    // Lists a paged Fabric collection (workspaces / lakehouses / warehouses) and returns the id of the first item whose
    // displayName matches (case-insensitive), or null. The list endpoints share the {value:[{id,displayName}], continuationToken} shape.
    private async Task<string?> FindByNameAsync(string baseUrl, string displayName, CancellationToken ct)
    {
        string? continuation = null;
        do
        {
            var url = continuation is null ? baseUrl : baseUrl + "?continuationToken=" + Uri.EscapeDataString(continuation);
            using var req = await NewRequestAsync(HttpMethod.Get, url, ct).ConfigureAwait(false);
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"List failed ({(int)resp.StatusCode}): {body}");

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("value", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var name = item.TryGetProperty("displayName", out var n) ? n.GetString() : null;
                    if (string.Equals(name, displayName, StringComparison.OrdinalIgnoreCase))
                        return item.TryGetProperty("id", out var id) ? id.GetString() : null;
                }
            }
            continuation = doc.RootElement.TryGetProperty("continuationToken", out var ctk) ? ctk.GetString() : null;
        } while (!string.IsNullOrEmpty(continuation));

        return null;
    }

    private static string ReadId(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 } s
            ? s
            : throw new InvalidOperationException("Notebook operation succeeded but no id was returned.");
    }

    // Polls a Fabric long-running operation from the 202 response's Location header until it stops Running. When
    // fetchResult is true (create), returns the operation result item JSON ({location}/result); otherwise returns "".
    private async Task<string> PollOperationAsync(HttpResponseMessage accepted, CancellationToken ct, bool fetchResult)
    {
        var location = accepted.Headers.Location?.ToString();
        if (string.IsNullOrEmpty(location))
            throw new InvalidOperationException("Fabric returned 202 Accepted without a Location header.");

        var delay = accepted.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(3);
        if (delay <= TimeSpan.Zero) delay = TimeSpan.FromSeconds(3);

        for (var attempt = 0; attempt < 120; attempt++)
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);

            using var req = await NewRequestAsync(HttpMethod.Get, location, ct).ConfigureAwait(false);
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new InvalidOperationException($"Fabric operation poll failed ({(int)resp.StatusCode}): {body}");

            using var doc = JsonDocument.Parse(body);
            var status = doc.RootElement.TryGetProperty("status", out var s) ? s.GetString() : null;

            if (string.Equals(status, "Succeeded", StringComparison.OrdinalIgnoreCase))
            {
                if (!fetchResult) return "";
                var resultUrl = location.TrimEnd('/') + "/result";
                using var rreq = await NewRequestAsync(HttpMethod.Get, resultUrl, ct).ConfigureAwait(false);
                using var rresp = await Http.SendAsync(rreq, ct).ConfigureAwait(false);
                var rbody = await rresp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!rresp.IsSuccessStatusCode)
                    throw new InvalidOperationException($"Fabric operation result fetch failed ({(int)rresp.StatusCode}): {rbody}");
                return rbody;
            }
            if (string.Equals(status, "Failed", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(status, "Undetermined", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Fabric operation {status}: {body}");

            delay = resp.Headers.RetryAfter?.Delta ?? delay;
            if (delay <= TimeSpan.Zero) delay = TimeSpan.FromSeconds(3);
        }

        throw new TimeoutException("Fabric operation did not complete within the polling window.");
    }
}
