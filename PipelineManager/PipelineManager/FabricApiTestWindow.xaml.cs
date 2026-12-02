using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Azure.Core;
using Azure.Identity;
using PipelineManager.Data;

namespace PipelineManager;

/// <summary>
/// Diagnostic screen: proves we can reach the Fabric REST API with an interactive USER token (no service principal, no
/// tenant setting) and read an existing notebook's definition by GUID. It reads NotebookName/NotebookId from the lakehouse
/// control table, then POSTs getDefinition for the chosen notebook and dumps the (base64-decoded) result. Create comes
/// later, once the payload shape is confirmed from a real fetch.
/// </summary>
public partial class FabricApiTestWindow : Window
{
    private const string FabricScope = "https://api.fabric.microsoft.com/.default";
    private const string DefaultWorkspaceId = "6fd3b275-5005-4f7a-ad1e-2ced0e2fd142";
    private const string DefaultTenantId = "1a58d276-b83f-4385-b9d2-0417f6191864";

    private static readonly HttpClient Http = new();
    private static InteractiveBrowserCredential? _cred;   // cached so the browser sign-in happens once per app run

    private readonly string _connectionString;

    private sealed record NotebookPick(string Name, string Id)
    {
        public string Display => $"{Name}  ·  {Id}";
    }

    public FabricApiTestWindow(string connectionString)
    {
        _connectionString = connectionString ?? "";
        InitializeComponent();
        WorkspaceIdBox.Text = DefaultWorkspaceId;
        TenantIdBox.Text = DefaultTenantId;
    }

    // Reads the per-table notebook name + GUID straight from the lakehouse control table (via the existing repo).
    private async void LoadNotebooks_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            StatusText.Text = "Loading notebooks from the control table…";
            var rows = await new PipelineRepository(_connectionString).GetTablesLakehouseAsync();
            var picks = rows
                .Where(r => !string.IsNullOrWhiteSpace(r.NotebookId))
                .Select(r => new NotebookPick(r.NotebookName, r.NotebookId.Trim()))
                .GroupBy(p => p.Id).Select(g => g.First())
                .OrderBy(p => p.Name)
                .ToList();
            NotebookCombo.ItemsSource = picks;
            if (picks.Count > 0)
            {
                NotebookCombo.SelectedIndex = 0;
            }
            StatusText.Text = $"Loaded {picks.Count} notebook(s) with a GUID.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Load failed: " + ex.Message;
            OutputBox.Text = ex.ToString();
        }
    }

    private async void FetchDefinition_Click(object sender, RoutedEventArgs e)
    {
        if (NotebookCombo.SelectedItem is not NotebookPick pick)
        {
            StatusText.Text = "Pick a notebook first (Load notebooks).";
            return;
        }
        var workspaceId = WorkspaceIdBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(workspaceId))
        {
            StatusText.Text = "Workspace ID is required.";
            return;
        }

        try
        {
            StatusText.Text = "Acquiring Fabric token (a browser sign-in may appear the first time)…";
            var token = await GetTokenAsync();

            StatusText.Text = $"Fetching definition for {pick.Name}…";
            var url = $"https://api.fabric.microsoft.com/v1/workspaces/{workspaceId}/notebooks/{pick.Id}/getDefinition?format=ipynb";
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var resp = await Http.SendAsync(req);

            // getDefinition is a long-running operation: 202 + Location(operation). Poll the operation to completion,
            // then GET its /result -- the operation itself only returns status; the definition lives at the result URL.
            if (resp.StatusCode == HttpStatusCode.Accepted && resp.Headers.Location is { } opUrl)
            {
                var (state, statusBody) = await PollOperationAsync(opUrl, token);
                if (!string.Equals(state, "Succeeded", StringComparison.OrdinalIgnoreCase))
                {
                    OutputBox.Text = $"Operation ended: {state}\n\n{statusBody}";
                    StatusText.Text = $"Operation {state}.";
                    return;
                }
                var resultUrl = opUrl.AbsoluteUri.TrimEnd('/') + "/result";
                using var resultReq = new HttpRequestMessage(HttpMethod.Get, resultUrl);
                resultReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                resp = await Http.SendAsync(resultReq);
            }

            var body = await resp.Content.ReadAsStringAsync();
            var sb = new StringBuilder();
            sb.AppendLine($"HTTP {(int)resp.StatusCode} {resp.StatusCode}   {url}");
            sb.AppendLine(new string('-', 70));
            sb.AppendLine(resp.IsSuccessStatusCode ? DecodeDefinition(body) : body);
            OutputBox.Text = sb.ToString();
            StatusText.Text = resp.IsSuccessStatusCode ? "Done." : $"Request failed ({(int)resp.StatusCode}).";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Fetch failed: " + ex.Message;
            OutputBox.Text = ex.ToString();
        }
    }

    private async Task<string> GetTokenAsync()
    {
        if (_cred is null)
        {
            var opts = new InteractiveBrowserCredentialOptions { TenantId = NullIfEmpty(TenantIdBox.Text) };
            if (NullIfEmpty(ClientIdBox.Text) is { } clientId)
            {
                opts.ClientId = clientId;
            }
            _cred = new InteractiveBrowserCredential(opts);
        }
        var tok = await _cred.GetTokenAsync(new TokenRequestContext(new[] { FabricScope }), CancellationToken.None);
        return tok.Token;
    }

    // Poll the operation-status URL until the operation reaches a terminal state; return (state, lastBody).
    private async Task<(string State, string Body)> PollOperationAsync(Uri operationUrl, string token)
    {
        var lastBody = "";
        for (var i = 0; i < 60; i++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, operationUrl);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var resp = await Http.SendAsync(req);
            lastBody = await resp.Content.ReadAsStringAsync();
            var state = TryGetStatus(lastBody);
            if (string.Equals(state, "Succeeded", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(state, "Failed", StringComparison.OrdinalIgnoreCase))
            {
                return (state, lastBody);
            }
            await Task.Delay(1500);
        }
        return ("Timeout", lastBody);
    }

    private static string TryGetStatus(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("status", out var s) ? (s.GetString() ?? "") : "";
        }
        catch
        {
            return "";
        }
    }

    // Decode each definition part: pretty-print the ipynb cell-by-cell (real multi-line source, type, tags, and the
    // default-lakehouse binding; cell OUTPUTS stripped) and indent the .platform JSON -- readable and copyable as a unit.
    private static string DecodeDefinition(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("definition", out var def) ||
                !def.TryGetProperty("parts", out var parts))
            {
                return json;
            }
            var sb = new StringBuilder();
            if (def.TryGetProperty("format", out var fmt))
            {
                sb.AppendLine($"format: {fmt.GetString()}");
                sb.AppendLine();
            }
            foreach (var part in parts.EnumerateArray())
            {
                var path = part.TryGetProperty("path", out var p) ? p.GetString() ?? "(no path)" : "(no path)";
                sb.AppendLine($"================  part: {path}  ================");
                if (part.TryGetProperty("payload", out var payload) && payload.GetString() is { } b64)
                {
                    string text;
                    try
                    {
                        text = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                    }
                    catch
                    {
                        sb.AppendLine("(payload is not base64 text; raw below)");
                        sb.AppendLine(b64);
                        sb.AppendLine();
                        continue;
                    }
                    sb.AppendLine(path.EndsWith(".ipynb", StringComparison.OrdinalIgnoreCase)
                        ? PrettyIpynb(text)
                        : PrettyJson(text));
                }
                sb.AppendLine();
            }
            return sb.ToString();
        }
        catch
        {
            return json;
        }
    }

    // Render an ipynb readably: surface the default-lakehouse binding, then each cell as real multi-line source with its
    // type and tags. Cell OUTPUTS are intentionally skipped -- they're the bulk of the noise and irrelevant to the shape.
    private static string PrettyIpynb(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var sb = new StringBuilder();

            if (root.TryGetProperty("metadata", out var meta)
                && meta.TryGetProperty("dependencies", out var deps)
                && deps.TryGetProperty("lakehouse", out var lh))
            {
                sb.AppendLine("--- default lakehouse (metadata.dependencies.lakehouse) ---");
                sb.AppendLine(PrettyJson(lh.GetRawText()));
                sb.AppendLine();
            }

            if (root.TryGetProperty("cells", out var cells) && cells.ValueKind == JsonValueKind.Array)
            {
                var i = 0;
                foreach (var cell in cells.EnumerateArray())
                {
                    i++;
                    var type = cell.TryGetProperty("cell_type", out var ct) ? ct.GetString() : "?";
                    var tags = "";
                    if (cell.TryGetProperty("metadata", out var cm)
                        && cm.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Array)
                    {
                        var joined = string.Join(",", t.EnumerateArray()
                            .Select(x => x.GetString()).Where(x => !string.IsNullOrEmpty(x)));
                        if (joined.Length > 0)
                        {
                            tags = $"  tags=[{joined}]";
                        }
                    }
                    sb.AppendLine($"----- CELL {i} [{type}]{tags} -----");
                    sb.AppendLine(CellSource(cell));
                    sb.AppendLine();
                }
            }
            return sb.ToString();
        }
        catch
        {
            return json;
        }
    }

    // ipynb cell source is an array of line strings (each usually ending in \n) -- join to real multi-line text.
    private static string CellSource(JsonElement cell)
    {
        if (!cell.TryGetProperty("source", out var src))
        {
            return "";
        }
        return src.ValueKind == JsonValueKind.Array
            ? string.Concat(src.EnumerateArray().Select(e => e.GetString() ?? ""))
            : src.GetString() ?? "";
    }

    private static string PrettyJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
        }
        catch
        {
            return json;
        }
    }

    // Copy the whole rendered definition to the clipboard, as one unit for review.
    private void CopyOutput_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(OutputBox.Text))
        {
            Clipboard.SetText(OutputBox.Text);
            StatusText.Text = "Output copied to clipboard.";
        }
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
