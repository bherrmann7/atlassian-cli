using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AtlCli;

public partial class AtlassianClient
{
    private readonly HttpClient _jiraHttp;
    private readonly HttpClient _bbHttp;
    private readonly AtlassianConfig _config;

    public AtlassianClient(AtlassianConfig config, bool asCurl = false)
    {
        _config = config;

        _jiraHttp = asCurl ? new HttpClient(new CurlHandler()) : new HttpClient();
        _jiraHttp.BaseAddress = new Uri(config.JiraBaseUrl);
        _jiraHttp.DefaultRequestHeaders.Authorization = BasicAuth(config.Email, config.JiraToken);
        _jiraHttp.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        _bbHttp = asCurl ? new HttpClient(new CurlHandler()) : new HttpClient();
        _bbHttp.BaseAddress = new Uri("https://api.bitbucket.org");
        _bbHttp.DefaultRequestHeaders.Authorization = BasicAuth(config.Email, config.BitbucketToken);
        _bbHttp.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    private static AuthenticationHeaderValue BasicAuth(string user, string token) =>
        new("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($"{user}:{token}")));

    // --- Jira ---

    public async Task<JsonNode> GetIssueAsync(string key)
    {
        var pointsField = await ResolveStoryPointsFieldAsync();
        var resp = await _jiraHttp.GetAsync($"/rest/api/3/issue/{Uri.EscapeDataString(key)}?fields=status,summary,description,comment,issuetype,priority,labels,assignee,issuelinks,attachment,{pointsField}");
        resp.EnsureSuccessStatusCode();
        var node = await JsonNode.ParseAsync(await resp.Content.ReadAsStreamAsync())
                   ?? throw new HttpRequestException($"Empty response fetching issue {key}.");

        // Surface the story-point custom field under a readable name so callers can script
        // against .fields.storyPoints instead of an instance-specific customfield id. Always
        // present: null when the field is unset on the issue.
        if (node["fields"] is JsonObject fields)
        {
            // Jira omits a requested field entirely when the id is not valid for the instance.
            // Reporting that as an unset value would make a misconfigured field indistinguishable
            // from a genuinely unpointed ticket, so fail instead.
            if (!fields.ContainsKey(pointsField))
                throw new InvalidOperationException(
                    $"Jira did not return {pointsField} for {key} — it is probably not a valid " +
                    $"field id on {_config.JiraBaseUrl}. Check the Atlassian:StoryPointsField user secret.");

            fields.Remove(pointsField, out var storyPoints);
            fields["storyPoints"] = storyPoints;
        }

        return node;
    }

    public async Task<string> GetMyAccountIdAsync()
    {
        var resp = await _jiraHttp.GetAsync("/rest/api/3/myself");
        resp.EnsureSuccessStatusCode();
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement.GetProperty("accountId").GetString()!;
    }

    public async Task<JsonElement> CreateIssueAsync(string project, string issueType, string summary, string? assignee)
    {
        var fields = new Dictionary<string, object?>
        {
            ["project"] = new { key = project },
            ["issuetype"] = new { name = issueType },
            ["summary"] = summary,
        };

        if (!string.IsNullOrEmpty(assignee))
        {
            var accountId = assignee == "@me" ? await GetMyAccountIdAsync() : assignee;
            fields["assignee"] = new { accountId };
        }

        var json = JsonSerializer.Serialize(new { fields });
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        var resp = await _jiraHttp.PostAsync("/rest/api/3/issue", content);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Create issue failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement;
    }

    public async Task LinkIssuesAsync(string fromKey, string toKey, string linkType)
    {
        var payload = new
        {
            type = new { name = linkType },
            inwardIssue = new { key = fromKey },
            outwardIssue = new { key = toKey }
        };
        var json = JsonSerializer.Serialize(payload);
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        var resp = await _jiraHttp.PostAsync("/rest/api/3/issueLink", content);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Link issues failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        // 201 Created with an empty body — nothing to parse.
    }

    // An issue's links, each with the link id unlink needs, its type, which side this issue is on,
    // and the other issue. The same pair can be linked twice (once from each side); this shows both.
    // Every status change an issue has been through, oldest first.
    public async Task<List<StatusChange>> GetStatusHistoryAsync(string key) =>
        (await GetFieldHistoryAsync(key))
            .Where(c => c.Field == "status")
            .Select(c => new StatusChange(c.At, c.By, c.From, c.To))
            .ToList();

    // Every field change an issue has been through (status, assignee, sprint, labels, fix version,
    // description...), oldest first. The changelog endpoint pages at 100 entries and reports
    // isLast, so it is followed to the end.
    public async Task<List<FieldChange>> GetFieldHistoryAsync(string key)
    {
        var changes = new List<FieldChange>();
        for (int startAt = 0; ;)
        {
            var resp = await _jiraHttp.GetAsync($"/rest/api/3/issue/{Uri.EscapeDataString(key)}/changelog?startAt={startAt}&maxResults=100");
            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await resp.Content.ReadAsStringAsync();
                throw new HttpRequestException($"Get history for {key} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
            }
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
            if (!doc.RootElement.TryGetProperty("values", out var values) || values.GetArrayLength() == 0) break;
            foreach (var entry in values.EnumerateArray())
            {
                if (!entry.TryGetProperty("items", out var items)) continue;
                foreach (var item in items.EnumerateArray())
                {
                    var by = entry.TryGetProperty("author", out var author) && author.ValueKind == JsonValueKind.Object
                        ? Text(author, "displayName") : "";
                    changes.Add(new FieldChange(Text(entry, "created"), by, Text(item, "field"),
                        Text(item, "fromString"), Text(item, "toString")));
                }
            }
            startAt += values.GetArrayLength();
            if (doc.RootElement.TryGetProperty("isLast", out var last) && last.ValueKind == JsonValueKind.True) break;
        }
        return changes;

        static string Text(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }

    public async Task<List<IssueLinkInfo>> GetIssueLinksAsync(string key)
    {
        var resp = await _jiraHttp.GetAsync($"/rest/api/3/issue/{Uri.EscapeDataString(key)}?fields=issuelinks");
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Get links for {key} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        var links = new List<IssueLinkInfo>();
        if (!doc.RootElement.TryGetProperty("fields", out var f) || !f.TryGetProperty("issuelinks", out var arr))
            return links;
        foreach (var l in arr.EnumerateArray())
        {
            var type = l.GetProperty("type");
            bool outward = l.TryGetProperty("outwardIssue", out var other);
            if (!outward && !l.TryGetProperty("inwardIssue", out other)) continue;
            links.Add(new IssueLinkInfo(
                l.GetProperty("id").GetString() ?? "",
                type.GetProperty("name").GetString() ?? "",
                outward ? type.GetProperty("outward").GetString() ?? "" : type.GetProperty("inward").GetString() ?? "",
                other.GetProperty("key").GetString() ?? ""));
        }
        return links;
    }

    public async Task DeleteIssueLinkAsync(string linkId)
    {
        var resp = await _jiraHttp.DeleteAsync($"/rest/api/3/issueLink/{Uri.EscapeDataString(linkId)}");
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Delete link {linkId} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
    }

    // Subtasks are left alone: Jira refuses to delete an issue that has them unless deleteSubtasks=true,
    // and deleting them silently is a bigger act than the caller asked for.
    public async Task DeleteIssueAsync(string key)
    {
        var resp = await _jiraHttp.DeleteAsync($"/rest/api/3/issue/{Uri.EscapeDataString(key)}");
        await ThrowIfFailed(resp, $"delete {key}");
    }

    public async Task<JsonElement> CreateCommentAsync(string key, string text)
    {
        // Wrap plain text in a minimal ADF document: one paragraph per line so newlines
        // render. Empty lines become empty paragraphs (an ADF text node may not be "").
        var json = $"{{\"body\":{PlainTextToAdfJson(text)}}}";
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        var resp = await _jiraHttp.PostAsync($"/rest/api/3/issue/{Uri.EscapeDataString(key)}/comment", content);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Create comment failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement;
    }

    public static string PlainTextToAdfJson(string text)
    {
        var paragraphs = text.Replace("\r\n", "\n").Split('\n')
            .Select(line => line.Length == 0
                ? (object)new { type = "paragraph" }
                : new { type = "paragraph", content = new[] { new { type = "text", text = line } } })
            .ToArray();

        return JsonSerializer.Serialize(new { type = "doc", version = 1, content = paragraphs });
    }

    public async Task<JsonElement> CreateCommentAdfAsync(string key, string adfDocJson)
    {
        // adfDocJson is a raw ADF document body: { "version": 1, "type": "doc", "content": [...] }.
        // Validate it parses (throws on malformed input), then wrap it as the comment "body" without
        // re-serializing so the caller's exact ADF is preserved.
        using (JsonDocument.Parse(adfDocJson)) { }

        var json = $"{{\"body\":{adfDocJson}}}";
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        var resp = await _jiraHttp.PostAsync($"/rest/api/3/issue/{Uri.EscapeDataString(key)}/comment", content);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Create comment (ADF) failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement;
    }

    // Comments on an issue, newest last, as Jira returns them. Exists so comment-delete has a way to
    // find an id: the ids are in the full issue payload too, but that buries them under every other
    // field. Mirrors "bb pr-comments", which the resolve verb leans on the same way.
    public async Task<JsonElement> GetIssueCommentsAsync(string key)
    {
        var resp = await _jiraHttp.GetAsync($"/rest/api/3/issue/{Uri.EscapeDataString(key)}/comment");
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"List comments failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement.Clone();
    }

    // Replace one comment's body in place. The id, author and created date are kept; Jira stamps
    // "updated" and shows the comment as edited. adfDocJson is a raw ADF document, sent as-is.
    public async Task<JsonElement> UpdateIssueCommentAdfAsync(string key, string commentId, string adfDocJson)
    {
        using (JsonDocument.Parse(adfDocJson)) { }

        var url = $"/rest/api/3/issue/{Uri.EscapeDataString(key)}/comment/{Uri.EscapeDataString(commentId)}";
        var content = new StringContent($"{{\"body\":{adfDocJson}}}", Encoding.UTF8, "application/json");
        var resp = await _jiraHttp.PutAsync(url, content);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                throw new HttpRequestException($"No comment {commentId} on {key}. Run: atl-cli jira comments {key}");
            }
            if (resp.StatusCode == HttpStatusCode.Forbidden)
            {
                throw new HttpRequestException(
                    $"Not allowed to edit comment {commentId} on {key}. Jira permissions separate editing your own "
                    + $"comments from editing anyone's, and this token may only hold the former: {errBody}");
            }
            throw new HttpRequestException($"Edit comment {commentId} on {key} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement.Clone();
    }

    // Delete one comment. Jira answers 204 with no body.
    //
    // This is irreversible and there is no trash to recover from, so the caller is expected to have
    // confirmed -- see the --yes gate in Program.cs. A 404 means the comment is already gone (or the
    // id belongs to another issue); that is reported as such rather than thrown, because the caller
    // asked for an end state. A 403 is its own message: Jira distinguishes deleting your own comment
    // from deleting anyone's, and the token usually only has the former.
    public async Task<string> DeleteIssueCommentAsync(string key, string commentId)
    {
        var url = $"/rest/api/3/issue/{Uri.EscapeDataString(key)}/comment/{Uri.EscapeDataString(commentId)}";
        var resp = await _jiraHttp.DeleteAsync(url);

        if (resp.IsSuccessStatusCode)
        {
            return $"Deleted comment {commentId} on {key}";
        }

        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            return $"No comment {commentId} on {key} -- already deleted, or the id belongs to another issue";
        }

        var errBody = await resp.Content.ReadAsStringAsync();
        if (resp.StatusCode == HttpStatusCode.Forbidden)
        {
            throw new HttpRequestException(
                $"Not allowed to delete comment {commentId} on {key}. Jira permissions separate deleting your own "
                + $"comments from deleting anyone's, and this token may only hold the former: {errBody}");
        }

        throw new HttpRequestException($"Delete comment {commentId} on {key} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
    }

    public async Task<List<IssueAttachment>> ListIssueAttachmentsAsync(string key)
    {
        var resp = await _jiraHttp.GetAsync($"/rest/api/3/issue/{Uri.EscapeDataString(key)}?fields=attachment");
        resp.EnsureSuccessStatusCode();
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());

        var list = new List<IssueAttachment>();
        if (!doc.RootElement.TryGetProperty("fields", out var fields)
            || !fields.TryGetProperty("attachment", out var atts)
            || atts.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var a in atts.EnumerateArray())
        {
            string? Str(string name) => a.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            list.Add(new IssueAttachment(
                Str("id") ?? "",
                Str("filename") ?? "",
                Str("mimeType") ?? "",
                a.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number ? sz.GetInt64() : 0,
                a.TryGetProperty("author", out var au) && au.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? "" : "",
                Str("created") ?? ""));
        }
        return list;
    }

    public async Task DownloadIssueAttachmentAsync(string attachmentId, string localPath)
    {
        // The content endpoint serves the file's own media type and rejects the client-wide
        // Accept: application/json, so ask for anything. It answers with a redirect to a media
        // host; HttpClient follows that and drops the Authorization header on the cross-host hop.
        using var req = new HttpRequestMessage(
            HttpMethod.Get, $"/rest/api/3/attachment/content/{Uri.EscapeDataString(attachmentId)}");
        req.Headers.Accept.Clear();
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        var resp = await _jiraHttp.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        await using var fs = File.Create(localPath);
        await resp.Content.CopyToAsync(fs);
    }

    public async Task<JsonElement> AttachToIssueAsync(string key, string filePath)
    {
        // Jira's attachment endpoint is the one Jira API that is not JSON in: it takes a multipart
        // body, and it rejects the request unless X-Atlassian-Token: no-check is present. That
        // header is Atlassian's XSRF guard for form-style posts; without it the call fails with 403
        // and a message about the check, not about permissions, which is misleading to debug.
        using var form = new MultipartFormDataContent();
        await using var stream = File.OpenRead(filePath);
        var fileContent = new StreamContent(stream);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(GuessMediaType(filePath));

        // The field must be named "file"; the endpoint ignores any other name and reports success
        // with an empty array, which looks like a silent no-op rather than an error.
        form.Add(fileContent, "file", Path.GetFileName(filePath));

        using var req = new HttpRequestMessage(
            HttpMethod.Post, $"/rest/api/3/issue/{Uri.EscapeDataString(key)}/attachments")
        {
            Content = form
        };
        req.Headers.Add("X-Atlassian-Token", "no-check");

        var resp = await _jiraHttp.SendAsync(req);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Attach failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }

        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement;
    }

    /// <summary>
    /// Content type from the file extension. Jira stores whatever it is told, but it only renders an
    /// attachment inline — which is the point of attaching a screenshot — when the type is a real
    /// image type rather than the octet-stream default.
    /// </summary>
    private static string GuessMediaType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".pdf" => "application/pdf",
        ".txt" or ".log" => "text/plain",
        ".md" => "text/markdown",
        ".json" => "application/json",
        ".csv" => "text/csv",
        _ => "application/octet-stream"
    };

    /// <summary>
    /// Uploads a file to the repository's Downloads area and returns the URL that serves it.
    /// </summary>
    /// <remarks>
    /// Bitbucket has no attachment concept for pull requests: a description can only reference an
    /// image that is already hosted somewhere the reviewer's browser can reach. Downloads is the
    /// only such place inside the repository itself, so it is what a PR image has to use. The
    /// returned URL is on bitbucket.org rather than api.bitbucket.org — the API host serves JSON and
    /// a redirect that markdown will not render.
    /// </remarks>
    public async Task<string> UploadDownloadAsync(string filePath)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";

        using var form = new MultipartFormDataContent();
        await using var stream = File.OpenRead(filePath);
        var fileContent = new StreamContent(stream);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(GuessMediaType(filePath));

        // The field name here is "files", plural — unlike Jira's "file". Getting it wrong returns
        // 400 with an empty error body, which gives no hint about the field at all.
        var fileName = Path.GetFileName(filePath);
        form.Add(fileContent, "files", fileName);

        var resp = await _bbHttp.PostAsync($"{repoPath}/downloads", form);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Upload failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }

        return $"https://bitbucket.org/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}/downloads/{Uri.EscapeDataString(fileName)}";
    }

    public async Task SetDescriptionAsync(string key, string text)
    {
        // Same plain-text -> ADF wrapping as CreateCommentAsync: one paragraph per line.
        var paragraphs = text.Replace("\r\n", "\n").Split('\n')
            .Select(line => line.Length == 0
                ? (object)new { type = "paragraph" }
                : new { type = "paragraph", content = new[] { new { type = "text", text = line } } })
            .ToArray();

        var adf = new { type = "doc", version = 1, content = paragraphs };
        var payload = new { fields = new { description = adf } };
        var json = JsonSerializer.Serialize(payload);
        await PutIssueFieldsAsync(key, json, "Set description");
    }

    public async Task SetDescriptionAdfAsync(string key, string adfDocJson)
    {
        // adfDocJson is a raw ADF document body: { "version": 1, "type": "doc", "content": [...] }.
        using (JsonDocument.Parse(adfDocJson)) { }
        var json = $"{{\"fields\":{{\"description\":{adfDocJson}}}}}";
        await PutIssueFieldsAsync(key, json, "Set description");
    }

    // Assignee is set by account id; "@me" resolves to the caller, null unassigns.
    public async Task SetAssigneeAsync(string key, string? assignee)
    {
        var accountId = assignee == "@me" ? await GetMyAccountIdAsync() : assignee;
        var payload = new { fields = new { assignee = accountId == null ? null : new { accountId } } };
        var json = JsonSerializer.Serialize(payload);
        await PutIssueFieldsAsync(key, json, "Set assignee");
    }

    // Summary is a plain string field, not ADF — no document wrapping, unlike description.
    public async Task SetSummaryAsync(string key, string summary)
    {
        var payload = new { fields = new { summary } };
        var json = JsonSerializer.Serialize(payload);
        await PutIssueFieldsAsync(key, json, "Set summary");
    }

    // Priority names are instance-specific ("High", or "High - A" in a customised scheme); Jira answers
    // 400 with its reason for a name it does not know, which PutIssueFieldsAsync surfaces.
    public async Task SetPriorityAsync(string key, string priorityName)
    {
        var payload = new { fields = new { priority = new { name = priorityName } } };
        var json = JsonSerializer.Serialize(payload);
        await PutIssueFieldsAsync(key, json, "Set priority");
    }

    public async Task<List<string>> GetPriorityNamesAsync()
    {
        var resp = await _jiraHttp.GetAsync("/rest/api/3/priority");
        await ThrowIfFailed(resp, "list priorities");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        return doc.RootElement.EnumerateArray()
            .Select(p => p.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "")
            .Where(n => n.Length > 0).ToList();
    }

    // Jira allows an issue-type change through edit only between types that share a workflow and
    // field configuration (Story <-> Task in most projects). Anything else is a web-UI "Move", and
    // the PUT answers 400 with Jira's reason, which PutIssueFieldsAsync surfaces.
    public async Task SetIssueTypeAsync(string key, string typeName)
    {
        var payload = new { fields = new { issuetype = new { name = typeName } } };
        var json = JsonSerializer.Serialize(payload);
        await PutIssueFieldsAsync(key, json, "Set issue type");
    }

    // Labels go through "update" add/remove operations, not "fields", so the issue's other
    // labels are left alone. Adding one it already has, or removing one it lacks, is a no-op.
    public async Task UpdateLabelsAsync(string key, IEnumerable<string> add, IEnumerable<string> remove)
    {
        var ops = add.Select(l => new Dictionary<string, string> { ["add"] = l })
            .Concat(remove.Select(l => new Dictionary<string, string> { ["remove"] = l }))
            .ToList();
        var payload = new { update = new { labels = ops } };
        var json = JsonSerializer.Serialize(payload);
        await PutIssueFieldsAsync(key, json, "Update labels");
    }

    private async Task PutIssueFieldsAsync(string key, string json, string operation)
    {
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        var resp = await _jiraHttp.PutAsync($"/rest/api/3/issue/{Uri.EscapeDataString(key)}", content);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"{operation} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
    }

    // Story points live in a custom field whose id differs per Jira instance, so it cannot be
    // hardcoded. Company-managed projects name it "Story Points"; team-managed projects use
    // "Story point estimate" — an instance may expose either or both, hence the ordered probe
    // and the config override for disambiguation.
    private static readonly string[] StoryPointsFieldNames = ["Story Points", "Story point estimate"];
    private string? _storyPointsField;

    private async Task<string> ResolveStoryPointsFieldAsync()
    {
        if (!string.IsNullOrWhiteSpace(_config.StoryPointsField))
            return _config.StoryPointsField;

        if (_storyPointsField is not null)
            return _storyPointsField;

        var resp = await _jiraHttp.GetAsync("/rest/api/3/field");
        resp.EnsureSuccessStatusCode();
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());

        var candidates = doc.RootElement.EnumerateArray()
            .Select(f => (
                Id: f.TryGetProperty("id", out var id) ? id.GetString() : null,
                Name: f.TryGetProperty("name", out var name) ? name.GetString() : null))
            .Where(f => f.Id is not null && StoryPointsFieldNames.Contains(f.Name, StringComparer.OrdinalIgnoreCase))
            .ToList();

        // Probe in preference order rather than taking the first match, so an instance carrying
        // both fields resolves to "Story Points" deterministically.
        foreach (var wanted in StoryPointsFieldNames)
        {
            var match = candidates.Where(c => string.Equals(c.Name, wanted, StringComparison.OrdinalIgnoreCase)).ToList();
            if (match.Count == 1)
                return _storyPointsField = match[0].Id!;

            // Same name, several ids — only the operator can say which one they mean.
            if (match.Count > 1)
                throw new InvalidOperationException(
                    $"Ambiguous story-point field: {match.Count} fields named \"{wanted}\" " +
                    $"({string.Join(", ", match.Select(c => c.Id))}). " +
                    "Set the Atlassian:StoryPointsField user secret to pick one.");
        }

        throw new InvalidOperationException(
            $"Could not resolve a story-point field on {_config.JiraBaseUrl} (looked for " +
            $"{string.Join(" / ", StoryPointsFieldNames.Select(n => $"\"{n}\""))}). " +
            "Set the Atlassian:StoryPointsField user secret to the custom field id.");
    }

    public async Task SetStoryPointsAsync(string key, decimal points)
    {
        var field = await ResolveStoryPointsFieldAsync();
        var value = points.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var json = $"{{\"fields\":{{\"{field}\":{value}}}}}";
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        var resp = await _jiraHttp.PutAsync($"/rest/api/3/issue/{Uri.EscapeDataString(key)}", content);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Set story points failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
    }

    public async Task<Dictionary<string, IssueStatusInfo>> GetIssueStatusesAsync(IEnumerable<string> keys)
    {
        var keyList = string.Join(",", keys);
        var jql = Uri.EscapeDataString($"key in ({keyList})");
        var resp = await _jiraHttp.GetAsync($"/rest/api/3/search/jql?jql={jql}&fields=status,statuscategorychangedate&maxResults=50");
        resp.EnsureSuccessStatusCode();
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());

        var result = new Dictionary<string, IssueStatusInfo>();
        foreach (var issue in doc.RootElement.GetProperty("issues").EnumerateArray())
        {
            var key = issue.GetProperty("key").GetString()!;
            var fields = issue.GetProperty("fields");
            var status = fields.GetProperty("status").GetProperty("name").GetString()!;
            string? dateStr = null;
            if (fields.TryGetProperty("statuscategorychangedate", out var dateProp) && dateProp.ValueKind == JsonValueKind.String)
                dateStr = dateProp.GetString();
            result[key] = new IssueStatusInfo(status, dateStr);
        }
        return result;
    }

    public async Task<List<IssueSearchHit>> SearchIssuesAsync(string jql, int maxResults = 25, string? fields = null)
    {
        fields ??= "summary,status,issuetype,assignee";
        var hits = new List<IssueSearchHit>();
        string? pageToken = null;

        // Jira caps a page at 100 whatever maxResults asks for, so a larger limit means
        // following nextPageToken until the limit is met or the last page is reached.
        while (hits.Count < maxResults)
        {
            var url = $"/rest/api/3/search/jql?jql={Uri.EscapeDataString(jql)}&fields={Uri.EscapeDataString(fields)}&maxResults={Math.Min(maxResults - hits.Count, 100)}";
            if (pageToken != null) url += $"&nextPageToken={Uri.EscapeDataString(pageToken)}";
            var resp = await _jiraHttp.GetAsync(url);
            if (!resp.IsSuccessStatusCode)
            {
                // A malformed JQL comes back 400 with the parser's complaint in errorMessages;
                // EnsureSuccessStatusCode would discard exactly the part worth reading.
                var err = await resp.Content.ReadAsStringAsync();
                throw new HttpRequestException($"jira search failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {err[..Math.Min(err.Length, 400)]}");
            }

            var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
            if (!doc.RootElement.TryGetProperty("issues", out var issues) || issues.GetArrayLength() == 0) break;

            foreach (var issue in issues.EnumerateArray())
            {
                if (hits.Count >= maxResults) break;
                var key = issue.GetProperty("key").GetString()!;
                // Absent when --fields names only "key": Jira then sends no fields object at all.
                issue.TryGetProperty("fields", out var f);
                hits.Add(new IssueSearchHit(
                    key,
                    Str(f, "summary"),
                    Nested(f, "status", "name"),
                    Nested(f, "issuetype", "name"),
                    Nested(f, "assignee", "displayName")));
            }

            pageToken = Str(doc.RootElement, "nextPageToken");
            if (pageToken == null) break;
        }
        return hits;

        static string? Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        static string? Nested(JsonElement e, string name, string child) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? Str(v, child) : null;
    }

    // The Agile API lives under a different path prefix but the same host and auth
    // as the rest of Jira, so it rides on the same HttpClient.
    public async Task<List<SprintInfo>> GetSprintsAsync(string projectKey, string state = "active,future")
    {
        var boardsResp = await _jiraHttp.GetAsync($"/rest/agile/1.0/board?projectKeyOrId={Uri.EscapeDataString(projectKey)}");
        await ThrowIfFailed(boardsResp, "list boards");
        var boardsDoc = await JsonDocument.ParseAsync(await boardsResp.Content.ReadAsStreamAsync());

        var sprints = new List<SprintInfo>();
        foreach (var board in boardsDoc.RootElement.GetProperty("values").EnumerateArray())
        {
            var boardId = board.GetProperty("id").GetInt32();
            var boardName = board.GetProperty("name").GetString() ?? "";

            // Only scrum boards have sprints; a kanban board answers 400 here.
            var resp = await _jiraHttp.GetAsync($"/rest/agile/1.0/board/{boardId}/sprint?state={Uri.EscapeDataString(state)}");
            if (!resp.IsSuccessStatusCode) continue;

            var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
            foreach (var sp in doc.RootElement.GetProperty("values").EnumerateArray())
                sprints.Add(new SprintInfo(
                    sp.GetProperty("id").GetInt32(),
                    sp.GetProperty("name").GetString() ?? "",
                    sp.GetProperty("state").GetString() ?? "",
                    boardId, boardName,
                    Str(sp, "startDate"), Str(sp, "endDate"), Str(sp, "goal")));
        }
        return sprints;

        static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    public async Task AddIssueToSprintAsync(int sprintId, string issueKey)
    {
        var body = new JsonObject { ["issues"] = new JsonArray(issueKey) };
        var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        var resp = await _jiraHttp.PostAsync($"/rest/agile/1.0/sprint/{sprintId}/issue", content);
        await ThrowIfFailed(resp, $"add {issueKey} to sprint {sprintId}");
    }

    private static async Task ThrowIfFailed(HttpResponseMessage resp, string what)
    {
        if (resp.IsSuccessStatusCode) return;
        var err = await resp.Content.ReadAsStringAsync();
        throw new HttpRequestException($"{what} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {err[..Math.Min(err.Length, 400)]}");
    }

    public async Task<JsonElement> GetTransitionsAsync(string key)
    {
        var resp = await _jiraHttp.GetAsync($"/rest/api/3/issue/{Uri.EscapeDataString(key)}/transitions");
        resp.EnsureSuccessStatusCode();
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement;
    }

    public async Task TransitionIssueAsync(string key, string targetStatus)
    {
        var transitions = await GetTransitionsAsync(key);
        string? transitionId = null;

        foreach (var t in transitions.GetProperty("transitions").EnumerateArray())
        {
            if (string.Equals(t.GetProperty("name").GetString(), targetStatus, StringComparison.OrdinalIgnoreCase))
            {
                transitionId = t.GetProperty("id").GetString();
                break;
            }
        }

        if (transitionId is null)
        {
            var available = transitions.GetProperty("transitions").EnumerateArray()
                .Select(t => t.GetProperty("name").GetString());
            throw new InvalidOperationException(
                $"No transition to '{targetStatus}' found. Available: {string.Join(", ", available)}");
        }

        var body = JsonSerializer.Serialize(new { transition = new { id = transitionId } });
        var content = new StringContent(body, Encoding.UTF8, "application/json");
        var resp = await _jiraHttp.PostAsync($"/rest/api/3/issue/{Uri.EscapeDataString(key)}/transitions", content);
        resp.EnsureSuccessStatusCode();
    }

    // --- Confluence ---

    public async Task<string> GetConfluencePageAsync(string pageId, bool asText = false)
    {
        // Try the draft endpoint first; fall back to current if no draft exists.
        // Confluence Cloud's v2 page-by-id returns the published "current" version by
        // default, even if a draft has more recent edits, so we need an explicit query.
        var resp = await _jiraHttp.GetAsync($"/wiki/api/v2/pages/{pageId}?body-format=storage&get-draft=true");
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            resp = await _jiraHttp.GetAsync($"/wiki/api/v2/pages/{pageId}?body-format=storage");
        }
        resp.EnsureSuccessStatusCode();
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        var root = doc.RootElement;

        var title = root.GetProperty("title").GetString() ?? "";
        var body = root.GetProperty("body").GetProperty("storage").GetProperty("value").GetString() ?? "";

        if (asText)
            body = ConvertHtmlToText(body);

        return $"# {title}\n\n{body}";
    }

    public async Task<List<ConfluenceSearchHit>> SearchConfluenceAsync(string text, int limit = 25)
    {
        // CQL: search for the term across all current pages, ranked by relevance.
        // Quoted phrase so terms with hyphens or special chars don't break the parser.
        string cql = $"text ~ \"{text.Replace("\"", "\\\"")}\" and type = page";
        var url = $"/wiki/rest/api/search?cql={Uri.EscapeDataString(cql)}&limit={limit}";
        var resp = await _jiraHttp.GetAsync(url);
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"search failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {err[..Math.Min(err.Length, 400)]}");
        }
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        var hits = new List<ConfluenceSearchHit>();
        foreach (var r in doc.RootElement.GetProperty("results").EnumerateArray())
        {
            string? excerpt = r.TryGetProperty("excerpt", out var e) ? e.GetString() : null;
            var content = r.GetProperty("content");
            string id = content.GetProperty("id").GetString() ?? "";
            string title = content.GetProperty("title").GetString() ?? "";
            string? spaceKey = null;
            if (r.TryGetProperty("resultGlobalContainer", out var ctn) &&
                ctn.TryGetProperty("title", out var ctnt))
                spaceKey = ctnt.GetString();
            hits.Add(new ConfluenceSearchHit(id, title, spaceKey, excerpt));
        }
        return hits;
    }

    public async Task<List<ConfluenceAttachment>> ListConfluenceAttachmentsAsync(string pageId)
    {
        var resp = await _jiraHttp.GetAsync($"/wiki/api/v2/pages/{pageId}/attachments?limit=100");
        resp.EnsureSuccessStatusCode();
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        var list = new List<ConfluenceAttachment>();
        foreach (var a in doc.RootElement.GetProperty("results").EnumerateArray())
        {
            list.Add(new ConfluenceAttachment(
                Id: a.GetProperty("id").GetString() ?? "",
                Title: a.GetProperty("title").GetString() ?? "",
                MediaType: a.GetProperty("mediaType").GetString() ?? "",
                DownloadLink: a.TryGetProperty("downloadLink", out var d) ? d.GetString() : null
            ));
        }
        return list;
    }

    public async Task DownloadConfluenceAttachmentAsync(string downloadPath, string localPath)
    {
        // Confluence v2 attachments API returns links like "/download/attachments/...".
        // Those resolve under the /wiki context root on Cloud.
        var url = downloadPath.StartsWith("/wiki") ? downloadPath : "/wiki" + downloadPath;
        var resp = await _jiraHttp.GetAsync(url);
        resp.EnsureSuccessStatusCode();
        await using var fs = File.Create(localPath);
        await resp.Content.CopyToAsync(fs);
    }

    public async Task<string?> GetDrawioDiagramAsync(string pageId, string diagramName)
    {
        // Modern Confluence Cloud stores drawio diagrams as "custom-content".
        // First read the page body to find the custContentId, then fetch that
        // custom content's body (which holds the diagram XML).
        var pageResp = await _jiraHttp.GetAsync($"/wiki/api/v2/pages/{pageId}?body-format=storage");
        pageResp.EnsureSuccessStatusCode();
        var pageDoc = await JsonDocument.ParseAsync(await pageResp.Content.ReadAsStreamAsync());
        var storage = pageDoc.RootElement.GetProperty("body").GetProperty("storage").GetProperty("value").GetString() ?? "";

        var idMatch = Regex.Match(storage, @"name=""custContentId"">(\d+)<");
        if (!idMatch.Success)
            throw new HttpRequestException("No custContentId macro parameter found on the page.");
        var custId = idMatch.Groups[1].Value;

        var resp = await _jiraHttp.GetAsync($"/wiki/rest/api/content/{custId}?expand=body.storage,body.dynamic,body.view");
        if (!resp.IsSuccessStatusCode)
        {
            var err = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"custom-content fetch failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {err[..Math.Min(err.Length, 400)]}");
        }
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        if (doc.RootElement.TryGetProperty("body", out var bodyEl))
        {
            foreach (var key in new[] { "storage", "dynamic", "view", "raw" })
            {
                if (bodyEl.TryGetProperty(key, out var rep) &&
                    rep.TryGetProperty("value", out var v) &&
                    v.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(v.GetString()))
                {
                    return v.GetString();
                }
            }
        }
        return JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
    }

    public async Task<ConfluencePageMeta> GetConfluencePageMetaAsync(string pageId)
    {
        var resp = await _jiraHttp.GetAsync($"/wiki/api/v2/pages/{pageId}");
        resp.EnsureSuccessStatusCode();
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        var root = doc.RootElement;
        return new ConfluencePageMeta(
            Id: root.GetProperty("id").GetString() ?? "",
            Title: root.GetProperty("title").GetString() ?? "",
            SpaceId: root.GetProperty("spaceId").GetString() ?? "",
            Status: root.GetProperty("status").GetString() ?? "",
            VersionNumber: root.GetProperty("version").GetProperty("number").GetInt32(),
            ParentId: root.TryGetProperty("parentId", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null
        );
    }

    // Confluence storage bodies are XHTML: the body must begin with a markup element, not
    // stray text. The common trap is feeding `wiki page --raw` output straight back in — it
    // carries a leading "# {title}" display line, which Confluence silently wraps in a <p> and
    // applies, corrupting the top of the page. Reject it here with a clear, actionable message
    // rather than letting a "successful" update quietly prepend garbage.
    private static void RejectLeadingNonMarkup(string storageBody)
    {
        var trimmed = storageBody.TrimStart();
        if (trimmed.Length > 0 && trimmed[0] != '<')
        {
            var preview = trimmed.Length > 60 ? trimmed[..60] + "…" : trimmed;
            throw new ArgumentException(
                $"Storage body must start with an XHTML element, but starts with text: \"{preview}\". " +
                $"If this came from `wiki page --raw`, strip the leading \"# {{title}}\" line " +
                $"(everything before the first '<') before updating.");
        }
    }

    public async Task<ConfluencePageCreated> CreateConfluencePageAsync(string spaceId, string? parentId, string title, string storageBody, bool draft)
    {
        RejectLeadingNonMarkup(storageBody);
        var payload = new Dictionary<string, object?>
        {
            ["spaceId"] = spaceId,
            ["status"] = draft ? "draft" : "current",
            ["title"] = title,
            ["body"] = new { representation = "storage", value = storageBody }
        };
        if (!string.IsNullOrEmpty(parentId)) payload["parentId"] = parentId;

        var json = JsonSerializer.Serialize(payload);
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        var resp = await _jiraHttp.PostAsync("/wiki/api/v2/pages", content);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Create page failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        var root = doc.RootElement;
        var id = root.GetProperty("id").GetString() ?? "";
        var webui = root.TryGetProperty("_links", out var links) && links.TryGetProperty("webui", out var w) ? w.GetString() : null;
        int? version = root.TryGetProperty("version", out var vEl) && vEl.TryGetProperty("number", out var vNum) ? vNum.GetInt32() : null;
        return new ConfluencePageCreated(id, title, draft ? "draft" : "current", webui, version);
    }

    public async Task<ConfluencePageCreated> UpdateConfluencePageAsync(string pageId, string title, string storageBody, bool draft)
    {
        RejectLeadingNonMarkup(storageBody);
        var meta = await GetConfluencePageMetaAsync(pageId);
        // Drafts do not support version increments — Confluence requires version: 1.
        var nextVersion = draft ? 1 : meta.VersionNumber + 1;
        var payload = new
        {
            id = pageId,
            status = draft ? "draft" : "current",
            title,
            body = new { representation = "storage", value = storageBody },
            version = new { number = nextVersion }
        };
        var json = JsonSerializer.Serialize(payload);
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        var resp = await _jiraHttp.PutAsync($"/wiki/api/v2/pages/{pageId}", content);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Update page failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }

        // A 2xx does NOT guarantee the body was applied: Confluence can accept the request
        // and silently ignore a malformed storage body (e.g. stray leading text before the
        // root element), leaving the page unchanged at its old version. Verify against the
        // authoritative post-update state instead of trusting the request we sent.
        var after = await GetConfluencePageMetaAsync(pageId);
        if (!draft && after.VersionNumber <= meta.VersionNumber)
        {
            throw new HttpRequestException(
                $"Update page reported success but the page version did not advance " +
                $"(still v{after.VersionNumber}); Confluence did not apply the new body. " +
                $"The storage XHTML was likely rejected — check it is valid and does not " +
                $"begin with stray text before the root element.");
        }
        return new ConfluencePageCreated(pageId, after.Title, after.Status, null, after.VersionNumber);
    }

    private static string ConvertHtmlToText(string html)
    {
        var sb = new StringBuilder();
        var pos = 0;

        while (pos < html.Length)
        {
            // Look for the next table
            var tableStart = html.IndexOf("<table", pos, StringComparison.OrdinalIgnoreCase);
            if (tableStart < 0)
            {
                // No more tables — convert the rest as inline content
                AppendInlineHtml(sb, html[pos..]);
                break;
            }

            // Convert everything before the table
            if (tableStart > pos)
                AppendInlineHtml(sb, html[pos..tableStart]);

            // Find the closing </table>
            var tableEnd = html.IndexOf("</table>", tableStart, StringComparison.OrdinalIgnoreCase);
            if (tableEnd < 0) tableEnd = html.Length;
            else tableEnd += "</table>".Length;

            // Render the table as aligned ASCII
            AppendTable(sb, html[tableStart..tableEnd]);
            pos = tableEnd;
        }

        // Clean up: collapse multiple blank lines
        var text = BlankLinesRegex().Replace(sb.ToString(), "\n\n");
        return text.Trim();
    }

    private static void AppendTable(StringBuilder sb, string tableHtml)
    {
        var rows = new List<List<string>>();
        int headerRowCount = 0;

        // Parse rows
        var rowMatches = TableRowRegex().Matches(tableHtml);

        foreach (Match rowMatch in rowMatches)
        {
            var cells = new List<string>();
            bool rowIsHeader = rowMatch.Value.Contains("<th", StringComparison.OrdinalIgnoreCase);

            var cellMatches = TableCellRegex().Matches(rowMatch.Groups[1].Value);

            foreach (Match cellMatch in cellMatches)
            {
                var cellText = StripTags(cellMatch.Groups[1].Value).Trim();
                cells.Add(cellText);
            }

            if (cells.Count > 0)
            {
                rows.Add(cells);
                if (rowIsHeader) headerRowCount++;
            }
        }

        if (rows.Count == 0) return;

        // Determine column count and widths
        int colCount = rows.Max(r => r.Count);
        var widths = new int[colCount];
        foreach (var row in rows)
        {
            for (int c = 0; c < row.Count; c++)
                widths[c] = Math.Max(widths[c], row[c].Length);
        }

        // Clamp column widths: min 3 (for separator), max 50 (for terminal readability)
        const int maxColWidth = 50;
        for (int c = 0; c < colCount; c++)
            widths[c] = Math.Clamp(widths[c], 3, maxColWidth);

        if (sb.Length > 0 && sb[^1] != '\n') sb.AppendLine();
        sb.AppendLine();

        for (int r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            sb.Append('|');
            for (int c = 0; c < colCount; c++)
            {
                var cell = c < row.Count ? row[c] : "";
                if (cell.Length > maxColWidth)
                    cell = cell[..(maxColWidth - 1)] + "…";
                sb.Append(' ');
                sb.Append(cell.PadRight(widths[c]));
                sb.Append(" |");
            }
            sb.AppendLine();

            // Separator after the first row
            if (r == 0)
            {
                sb.Append('|');
                for (int c = 0; c < colCount; c++)
                {
                    sb.Append(' ');
                    sb.Append(new string('-', widths[c]));
                    sb.Append(" |");
                }
                sb.AppendLine();
            }
        }
        sb.AppendLine();
    }

    private static string StripTags(string html)
    {
        var sb = new StringBuilder();
        bool inTag = false;

        for (int i = 0; i < html.Length; i++)
        {
            if (html[i] == '<') { inTag = true; continue; }
            if (html[i] == '>') { inTag = false; continue; }
            if (inTag) continue;

            if (html[i] == '&')
            {
                int semi = html.IndexOf(';', i);
                if (semi > i && semi - i < 12)
                {
                    var entity = html[i..(semi + 1)];
                    sb.Append(DecodeEntity(entity));
                    i = semi;
                    continue;
                }
            }
            sb.Append(html[i]);
        }
        return sb.ToString();
    }

    private static void AppendInlineHtml(StringBuilder sb, string html)
    {
        int i = 0;
        bool inTag = false;
        string currentTag = "";
        bool isClosing = false;

        while (i < html.Length)
        {
            if (html[i] == '<')
            {
                inTag = true;
                int tagStart = i + 1;
                isClosing = tagStart < html.Length && html[tagStart] == '/';
                if (isClosing) tagStart++;
                int tagEnd = tagStart;
                while (tagEnd < html.Length && html[tagEnd] != ' ' && html[tagEnd] != '>' && html[tagEnd] != '/')
                    tagEnd++;
                currentTag = html[tagStart..tagEnd].ToLower();
                i++;
                continue;
            }

            if (html[i] == '>')
            {
                inTag = false;

                if (!isClosing)
                {
                    // Opening tags
                    if (currentTag is "h1" or "h2" or "h3" or "h4")
                    {
                        if (sb.Length > 0 && sb[^1] != '\n') sb.AppendLine();
                        sb.AppendLine();
                        sb.Append(currentTag switch
                        {
                            "h1" => "# ",
                            "h2" => "## ",
                            "h3" => "### ",
                            _ => "#### "
                        });
                    }
                    else if (currentTag is "li")
                    {
                        if (sb.Length > 0 && sb[^1] != '\n') sb.AppendLine();
                        sb.Append("- ");
                    }
                    else if (currentTag is "strong" or "b")
                    {
                        sb.Append("**");
                    }
                    else if (currentTag is "code")
                    {
                        sb.Append('`');
                    }
                    else if (currentTag is "br")
                    {
                        sb.AppendLine();
                    }
                }
                else
                {
                    // Closing tags — only add newline if not already on a fresh line
                    if (currentTag is "h1" or "h2" or "h3" or "h4" or "li" or "p")
                    {
                        if (sb.Length > 0 && sb[^1] != '\n')
                            sb.AppendLine();
                    }
                    else if (currentTag is "strong" or "b")
                    {
                        sb.Append("**");
                    }
                    else if (currentTag is "code")
                    {
                        sb.Append('`');
                    }
                    else if (currentTag is "ul" or "ol")
                    {
                        if (sb.Length > 0 && sb[^1] != '\n') sb.AppendLine();
                    }
                }

                i++;
                continue;
            }

            if (inTag) { i++; continue; }

            // Decode HTML entities
            if (html[i] == '&')
            {
                int semi = html.IndexOf(';', i);
                if (semi > i && semi - i < 12)
                {
                    sb.Append(DecodeEntity(html[i..(semi + 1)]));
                    i = semi + 1;
                    continue;
                }
            }

            sb.Append(html[i]);
            i++;
        }
    }

    private static string DecodeEntity(string entity) => entity switch
    {
        "&amp;" => "&",
        "&lt;" => "<",
        "&gt;" => ">",
        "&nbsp;" => " ",
        "&ldquo;" or "&rdquo;" => "\"",
        "&lsquo;" or "&rsquo;" => "'",
        "&rarr;" => "→",
        "&mdash;" => "—",
        "&ndash;" => "–",
        _ => entity
    };

    // --- Bitbucket ---

    public async Task<JsonElement> GetPipelinesAsync(int pagelen = 50)
    {
        var path = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}" +
                   $"/pipelines/?sort=-created_on&pagelen={pagelen}";
        var resp = await _bbHttp.GetAsync(path);
        resp.EnsureSuccessStatusCode();
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement;
    }

    public async Task<JsonElement> TriggerPipelineAsync(string branch, string? selectorType, string? selectorPattern, IReadOnlyList<(string Key, string Value)>? variables = null)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";

        // pipeline_ref_target with no selector runs the branch's default pipeline;
        // a "custom" selector + pattern runs a named custom: pipeline from bitbucket-pipelines.yml.
        var target = new Dictionary<string, object?>
        {
            ["type"] = "pipeline_ref_target",
            ["ref_type"] = "branch",
            ["ref_name"] = branch,
        };
        if (selectorType is not null)
        {
            target["selector"] = selectorPattern is not null
                ? new { type = selectorType, pattern = selectorPattern }
                : (object)new { type = selectorType };
        }

        var body = new Dictionary<string, object?> { ["target"] = target };
        // Run-time variables, as the web UI's "Run pipeline" form sends them.
        if (variables is { Count: > 0 })
            body["variables"] = variables.Select(v => new { key = v.Key, value = v.Value, secured = false }).ToList();
        var json = JsonSerializer.Serialize(body);
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        var resp = await _bbHttp.PostAsync($"{repoPath}/pipelines/", content);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Trigger pipeline failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement;
    }

    public async Task<Dictionary<string, PipelineStatus>> GetPipelineStatusesAsync(IEnumerable<string> branches)
    {
        var branchSet = new HashSet<string>(branches);
        var result = new Dictionary<string, PipelineStatus>();
        var data = await GetPipelinesAsync();

        foreach (var p in data.GetProperty("values").EnumerateArray())
        {
            var target = p.GetProperty("target");
            var refName = target.TryGetProperty("source", out var src) ? src.GetString()
                        : target.TryGetProperty("ref_name", out var rn) ? rn.GetString()
                        : null;

            if (refName is null || !branchSet.Contains(refName) || result.ContainsKey(refName))
                continue;

            var state = p.GetProperty("state");
            var stateName = state.GetProperty("name").GetString()!;
            var resultName = stateName == "COMPLETED"
                ? state.GetProperty("result").GetProperty("name").GetString()!
                : stateName;

            var buildNum = p.GetProperty("build_number").GetInt32();

            result[refName] = new PipelineStatus(resultName, buildNum);

            if (result.Count == branchSet.Count)
                break;
        }

        return result;
    }

    public async Task<List<PullRequestInfo>> GetPullRequestsAsync(string branch, string? state = null)
    {
        // Bitbucket states: OPEN, MERGED, DECLINED, SUPERSEDED. Multiple state params OR them.
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var q = $"source.branch.name=\"{branch}\"";
        var url = $"{repoPath}/pullrequests?q={Uri.EscapeDataString(q)}&pagelen=20&sort=-updated_on";
        if (!string.IsNullOrEmpty(state))
        {
            foreach (var s in state.Split(',', StringSplitOptions.RemoveEmptyEntries))
                url += $"&state={Uri.EscapeDataString(s.Trim().ToUpper())}";
        }
        else
        {
            // Default: include all terminal states so callers see merged/declined PRs too
            url += "&state=OPEN&state=MERGED&state=DECLINED&state=SUPERSEDED";
        }

        var resp = await _bbHttp.GetAsync(url);
        resp.EnsureSuccessStatusCode();
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());

        var results = new List<PullRequestInfo>();
        foreach (var pr in doc.RootElement.GetProperty("values").EnumerateArray())
        {
            var id = pr.GetProperty("id").GetInt32();
            var prState = pr.GetProperty("state").GetString() ?? "";
            var title = pr.GetProperty("title").GetString() ?? "";
            var href = pr.GetProperty("links").GetProperty("html").GetProperty("href").GetString() ?? "";
            var srcBranch = pr.GetProperty("source").GetProperty("branch").GetProperty("name").GetString() ?? "";
            string? closedOn = pr.TryGetProperty("closed_on", out var co) && co.ValueKind == JsonValueKind.String ? co.GetString() : null;
            results.Add(new PullRequestInfo(id, prState, title, href, srcBranch, closedOn));
        }
        return results;
    }

    // Every PR in the repo in the given states (default OPEN), newest update first. Follows `next` up to `limit`.
    public async Task<List<RepoPullRequest>> GetRepoPullRequestsAsync(string? state = null, int limit = 50)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var url = $"{repoPath}/pullrequests?pagelen=50&sort=-updated_on";
        foreach (var s in (string.IsNullOrEmpty(state) ? "OPEN" : state).Split(',', StringSplitOptions.RemoveEmptyEntries))
            url += $"&state={Uri.EscapeDataString(s.Trim().ToUpper())}";

        var results = new List<RepoPullRequest>();
        while (url != null && results.Count < limit)
        {
            var resp = await _bbHttp.GetAsync(url);
            resp.EnsureSuccessStatusCode();
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
            foreach (var pr in doc.RootElement.GetProperty("values").EnumerateArray())
            {
                if (results.Count >= limit) break;
                var author = pr.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.Object ? a : default;
                results.Add(new RepoPullRequest(
                    pr.GetProperty("id").GetInt32(),
                    Str(pr, "state") ?? "",
                    pr.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True,
                    Str(pr, "title") ?? "",
                    pr.GetProperty("links").GetProperty("html").GetProperty("href").GetString() ?? "",
                    author.ValueKind == JsonValueKind.Object ? Str(author, "display_name") ?? "" : "",
                    author.ValueKind == JsonValueKind.Object ? Str(author, "account_id") : null,
                    pr.GetProperty("source").GetProperty("branch").GetProperty("name").GetString() ?? "",
                    Str(pr, "updated_on")));
            }
            url = doc.RootElement.TryGetProperty("next", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        }
        return results;

        static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    // Fetch a single PR's current description (Bitbucket "markdown"-rendered body). Returns it verbatim
    // so it can be round-tripped straight back through pr-edit --description-file without losing edits.
    public async Task<string> GetPullRequestBodyAsync(int prId)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var resp = await _bbHttp.GetAsync($"{repoPath}/pullrequests/{prId}");
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Fetch pull request {prId} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String
            ? d.GetString() ?? ""
            : "";
    }

    // One PR by id: who wrote it, where it points, who has approved, and the build statuses reported
    // against its head commit. The head-commit statuses are what matter for "is this PR green" — a
    // branch-level pipeline lookup can return an older build that passed while a newer push is running.
    public async Task<PullRequestDetail> GetPullRequestAsync(int prId)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var resp = await _bbHttp.GetAsync($"{repoPath}/pullrequests/{prId}");
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Fetch pull request {prId} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        var pr = doc.RootElement;

        static string? Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        var author = pr.GetProperty("author");
        var source = pr.GetProperty("source");
        var dest = pr.GetProperty("destination");
        // The PR payload carries a 12-char abbreviated hash; the commit endpoint resolves it to the full one.
        var headShort = source.GetProperty("commit").GetProperty("hash").GetString()!;

        var approvals = new List<string>();
        if (pr.TryGetProperty("participants", out var parts))
        {
            foreach (var p in parts.EnumerateArray())
            {
                if (p.TryGetProperty("approved", out var a) && a.ValueKind == JsonValueKind.True)
                    approvals.Add(Str(p.GetProperty("user"), "display_name") ?? "");
            }
        }

        var commitResp = await _bbHttp.GetAsync($"{repoPath}/commit/{headShort}");
        commitResp.EnsureSuccessStatusCode();
        using var commitDoc = await JsonDocument.ParseAsync(await commitResp.Content.ReadAsStreamAsync());
        var headSha = commitDoc.RootElement.GetProperty("hash").GetString()!;

        var statusResp = await _bbHttp.GetAsync($"{repoPath}/commit/{headSha}/statuses?pagelen=100");
        statusResp.EnsureSuccessStatusCode();
        using var statusDoc = await JsonDocument.ParseAsync(await statusResp.Content.ReadAsStreamAsync());
        var builds = new List<CommitBuildStatus>();
        foreach (var s in statusDoc.RootElement.GetProperty("values").EnumerateArray())
        {
            builds.Add(new CommitBuildStatus(
                Str(s, "key") ?? "", Str(s, "name"), Str(s, "state") ?? "", Str(s, "url"), Str(s, "updated_on")));
        }

        // One word for scripts: no Pipelines status yet counts as PENDING (third-party checks such as
        // security scanners report within seconds of a push, long before the pipeline posts); any
        // failure or stop wins over a success from another status key; all-successful is SUCCESSFUL.
        var pipelineReported = builds.Any(b => b.Url?.Contains("/pipelines/results/") == true);
        var build = !pipelineReported ? "PENDING"
                  : builds.Any(b => b.State is "FAILED" or "STOPPED") ? "FAILED"
                  : builds.All(b => b.State == "SUCCESSFUL") ? "SUCCESSFUL"
                  : "INPROGRESS";

        var mergeQueue = await GetMergeQueueRunAsync(prId);

        return new PullRequestDetail(
            prId,
            Str(pr, "state") ?? "",
            pr.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True,
            Str(pr, "title") ?? "",
            pr.GetProperty("links").GetProperty("html").GetProperty("href").GetString() ?? "",
            Str(author, "display_name") ?? "",
            Str(author, "nickname"),
            Str(author, "account_id"),
            source.GetProperty("branch").GetProperty("name").GetString() ?? "",
            dest.GetProperty("branch").GetProperty("name").GetString() ?? "",
            headSha,
            Str(pr, "updated_on"),
            approvals,
            build,
            builds,
            mergeQueue);
    }

    // The newest develop merge-queue run for a PR, or null when it was never queued (within the last
    // `scanLimit` pipelines). Bitbucket has no merge-queue field on the PR; a queued PR shows up as a
    // pipeline on the ref `bitbucket-merge-queue-<id>` (selector `mergequeue-<branch>`), and the PR
    // merges when that run passes. Status: PENDING / IN_PROGRESS while queued, else the run's result
    // (SUCCESSFUL, FAILED, STOPPED, ERROR). A failed run drops the PR out of the queue.
    public async Task<MergeQueueRun?> GetMergeQueueRunAsync(int prId, int scanLimit = 200)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var refName = $"bitbucket-merge-queue-{prId}";
        string? url = $"{repoPath}/pipelines/?sort=-created_on&pagelen=100";
        int scanned = 0;
        while (url is not null && scanned < scanLimit)
        {
            var resp = await _bbHttp.GetAsync(url);
            resp.EnsureSuccessStatusCode();
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
            var root = doc.RootElement;
            foreach (var p in root.GetProperty("values").EnumerateArray())
            {
                scanned++;
                var target = p.GetProperty("target");
                if (!target.TryGetProperty("ref_name", out var rf) || rf.GetString() != refName) continue;
                var state = p.GetProperty("state");
                var stateName = state.GetProperty("name").GetString() ?? "";
                var result = state.TryGetProperty("result", out var r) && r.TryGetProperty("name", out var rn) ? rn.GetString() : null;
                return new MergeQueueRun(
                    p.GetProperty("build_number").GetInt32(),
                    stateName == "COMPLETED" && result is not null ? result : stateName,
                    p.TryGetProperty("created_on", out var c) ? c.GetString() : null,
                    p.TryGetProperty("creator", out var cr) && cr.TryGetProperty("display_name", out var dn) ? dn.GetString() : null);
            }
            url = root.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        return null;
    }

    // A PR's comments — general and inline arrive in one feed. An inline comment carries an `inline`
    // object naming the file and line; a reply carries `parent.id`. Deleted comments come back as
    // tombstones with no content, so they're skipped. pagelen=100 covers any realistic review thread
    // in one call (same "fetch a generous page, don't paginate" approach as the pipeline lookups).
    public async Task<List<PullRequestComment>> GetPullRequestCommentsAsync(int prId)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var resp = await _bbHttp.GetAsync($"{repoPath}/pullrequests/{prId}/comments?pagelen=100&sort=created_on");
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Fetch comments for pull request {prId} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());

        var results = new List<PullRequestComment>();
        foreach (var c in doc.RootElement.GetProperty("values").EnumerateArray())
        {
            if (c.TryGetProperty("deleted", out var del) && del.ValueKind == JsonValueKind.True) continue;

            var id = c.GetProperty("id").GetInt32();
            var text = c.TryGetProperty("content", out var content) && content.TryGetProperty("raw", out var raw)
                ? raw.GetString() ?? "" : "";
            var author = c.TryGetProperty("user", out var u) && u.TryGetProperty("display_name", out var dn)
                ? dn.GetString() ?? "" : "";
            string? createdOn = c.TryGetProperty("created_on", out var co) && co.ValueKind == JsonValueKind.String ? co.GetString() : null;
            string? updatedOn = c.TryGetProperty("updated_on", out var uo) && uo.ValueKind == JsonValueKind.String ? uo.GetString() : null;

            string? inlinePath = null;
            int? inlineLine = null;
            if (c.TryGetProperty("inline", out var inl) && inl.ValueKind == JsonValueKind.Object)
            {
                inlinePath = inl.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
                // `to` is the line in the new file, `from` the old one; both are null for a file-level comment.
                if (inl.TryGetProperty("to", out var to) && to.ValueKind == JsonValueKind.Number) inlineLine = to.GetInt32();
                else if (inl.TryGetProperty("from", out var fr) && fr.ValueKind == JsonValueKind.Number) inlineLine = fr.GetInt32();
            }

            int? parentId = c.TryGetProperty("parent", out var par) && par.TryGetProperty("id", out var pid) && pid.ValueKind == JsonValueKind.Number
                ? pid.GetInt32() : null;

            results.Add(new PullRequestComment(id, author, createdOn, updatedOn, inlinePath, inlineLine, parentId, text));
        }
        return results;
    }

    // Add a general (non-inline) PR comment. Bitbucket takes the body as markdown in content.raw.
    // Pass parentId to reply to an existing comment instead of starting a new thread.
    // Inline comments anchor to a file and a line: `to` is a line number in the PR's new version
    // (added or context lines), `from` a line in the old version (only for removed lines). Bitbucket
    // anchors against the PR's current diff, so a line outside it shows up as a file-level comment.
    public async Task<JsonElement> PostPullRequestCommentAsync(int prId, string text, int? parentId = null,
        string? inlinePath = null, int? inlineLine = null, bool oldSide = false)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var fields = new Dictionary<string, object?> { ["content"] = new { raw = text } };
        if (parentId is not null) fields["parent"] = new { id = parentId.Value };
        if (inlinePath is not null)
        {
            var inline = new Dictionary<string, object> { ["path"] = inlinePath };
            if (inlineLine is not null) inline[oldSide ? "from" : "to"] = inlineLine.Value;
            fields["inline"] = inline;
        }

        var json = JsonSerializer.Serialize(fields);
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        var resp = await _bbHttp.PostAsync($"{repoPath}/pullrequests/{prId}/comments", content);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Comment on pull request {prId} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement.Clone();
    }

    // Replace an existing PR comment's body (markdown in content.raw). Only the comment's author can
    // edit it; anyone else gets a 403. The comment keeps its id, thread, and inline anchor.
    public async Task<JsonElement> UpdatePullRequestCommentAsync(int prId, int commentId, string text)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var json = JsonSerializer.Serialize(new { content = new { raw = text } });
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        var resp = await _bbHttp.PutAsync($"{repoPath}/pullrequests/{prId}/comments/{commentId}", content);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Edit comment {commentId} on pull request {prId} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement.Clone();
    }

    // Create a PR task. With a comment id the task hangs off that comment's thread, which is how the
    // Bitbucket UI's "create task" on a comment behaves; without one it is a PR-level task.
    public async Task<JsonElement> CreatePullRequestTaskAsync(int prId, string text, int? commentId = null)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var fields = new Dictionary<string, object?> { ["content"] = new { raw = text } };
        if (commentId is not null) fields["comment"] = new { id = commentId.Value };

        var content = new StringContent(JsonSerializer.Serialize(fields), Encoding.UTF8, "application/json");
        var resp = await _bbHttp.PostAsync($"{repoPath}/pullrequests/{prId}/tasks", content);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Create task on pull request {prId} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement.Clone();
    }

    // Mark a PR task resolved (or reopen it). Tasks are separate from comment threads: resolving the
    // thread a task hangs off does not close the task.
    public async Task<JsonElement> SetPullRequestTaskStateAsync(int prId, int taskId, bool resolved)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var json = JsonSerializer.Serialize(new { state = resolved ? "RESOLVED" : "UNRESOLVED" });
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        var resp = await _bbHttp.PutAsync($"{repoPath}/pullrequests/{prId}/tasks/{taskId}", content);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Update task {taskId} on pull request {prId} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement.Clone();
    }

    // Delete a PR comment. Bitbucket answers 204 and keeps the comment as a "deleted" stub, which
    // GetPullRequestCommentsAsync already skips. Only the comment's author (or a repo admin) can do it.
    public async Task<string> DeletePullRequestCommentAsync(int prId, int commentId)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var resp = await _bbHttp.DeleteAsync($"{repoPath}/pullrequests/{prId}/comments/{commentId}");
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Delete comment {commentId} on pull request {prId} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        return $"Deleted comment {commentId} on pull request {prId}";
    }

    // Mark a comment thread resolved (or reopen it with resolved: false).
    //
    // Send NO request body. The endpoint takes none, and posting an empty body with
    // Content-Type: application/json is rejected with a bare 400 Bad Request that says nothing about
    // why — so PostAsync(url, null) rather than an empty StringContent.
    //
    // Resolving something already resolved returns 409, and unresolving something already open returns
    // 404. Both mean the thread is in the requested state, so they are reported as success: the caller
    // asked for an end state, not for a transition.
    public async Task<string> ResolvePullRequestCommentAsync(int prId, int commentId, bool resolved = true)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var url = $"{repoPath}/pullrequests/{prId}/comments/{commentId}/resolve";

        var resp = resolved
            ? await _bbHttp.PostAsync(url, null)
            : await _bbHttp.DeleteAsync(url);

        if (resp.IsSuccessStatusCode)
        {
            return resolved ? $"Comment {commentId} on pull request {prId} resolved" : $"Comment {commentId} on pull request {prId} reopened";
        }

        if (resolved && resp.StatusCode == HttpStatusCode.Conflict)
        {
            return $"Comment {commentId} on pull request {prId} was already resolved";
        }

        if (!resolved && resp.StatusCode == HttpStatusCode.NotFound)
        {
            return $"Comment {commentId} on pull request {prId} was not resolved";
        }

        var errBody = await resp.Content.ReadAsStringAsync();
        var verb = resolved ? "Resolve" : "Reopen";
        throw new HttpRequestException($"{verb} comment {commentId} on pull request {prId} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
    }

    // Declines (closes without merging) a pull request. Like the resolve endpoint, this POST takes no
    // body. Declining a PR that is already declined or merged returns 4xx, which is reported as-is.
    public async Task<string> DeclinePullRequestAsync(int prId)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var resp = await _bbHttp.PostAsync($"{repoPath}/pullrequests/{prId}/decline", null);

        if (resp.IsSuccessStatusCode)
        {
            return $"Pull request {prId} declined";
        }

        var errBody = await resp.Content.ReadAsStringAsync();
        throw new HttpRequestException($"Decline pull request {prId} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
    }

    // Bitbucket only auto-applies a repo's default reviewers when a PR is created through the web UI;
    // the create-PR REST endpoint ignores them. To match the UI we resolve them ourselves. The author
    // can't be their own reviewer, so excludeUuid (the PR author) is dropped from the list.
    private async Task<List<object>> GetDefaultReviewersAsync(string? excludeUuid)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var reviewers = new List<object>();
        var url = $"{repoPath}/default-reviewers?pagelen=100";
        while (url is not null)
        {
            var resp = await _bbHttp.GetAsync(url);
            if (!resp.IsSuccessStatusCode) break;
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
            var root = doc.RootElement;
            foreach (var v in root.GetProperty("values").EnumerateArray())
            {
                if (!v.TryGetProperty("uuid", out var uuidEl)) continue;
                var uuid = uuidEl.GetString();
                if (uuid is null || uuid == excludeUuid) continue;
                reviewers.Add(new { uuid });
            }
            url = root.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        return reviewers;
    }

    public async Task<JsonElement> CreatePullRequestAsync(string source, string dest, string title, string? description, bool draft)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var fields = new Dictionary<string, object?>
        {
            ["title"] = title,
            ["source"] = new { branch = new { name = source } },
            ["destination"] = new { branch = new { name = dest } },
            ["draft"] = draft,
        };
        if (description is not null) fields["description"] = description;

        var json = JsonSerializer.Serialize(fields);
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        var resp = await _bbHttp.PostAsync($"{repoPath}/pullrequests", content);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Create pull request failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        var created = doc.RootElement.Clone();

        // The create endpoint ignores default reviewers, so attach them in a follow-up PUT now that the
        // create response has told us the author's uuid (the one account we must exclude). Best-effort:
        // a reviewer-attach failure shouldn't sink an otherwise-created PR — report the PR either way.
        var prId = created.GetProperty("id").GetInt32();
        string? authorUuid = created.TryGetProperty("author", out var a) && a.TryGetProperty("uuid", out var au)
            ? au.GetString() : null;
        var reviewers = await GetDefaultReviewersAsync(authorUuid);
        if (reviewers.Count > 0)
        {
            try { return await SetPullRequestReviewersAsync(prId, reviewers); }
            catch (HttpRequestException ex) { Console.Error.WriteLine($"warning: PR {prId} created but adding reviewers failed: {ex.Message}"); }
        }
        return created;
    }

    // Sets the reviewers on an existing PR via PUT. Bitbucket's PUT clears omitted fields, so we re-send
    // the current title/description/draft alongside the new reviewers to leave everything else intact.
    private async Task<JsonElement> SetPullRequestReviewersAsync(int id, List<object> reviewers)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var getResp = await _bbHttp.GetAsync($"{repoPath}/pullrequests/{id}");
        getResp.EnsureSuccessStatusCode();
        using var current = await JsonDocument.ParseAsync(await getResp.Content.ReadAsStreamAsync());
        var root = current.RootElement;

        var fields = new Dictionary<string, object?>
        {
            ["title"] = root.GetProperty("title").GetString(),
            ["description"] = root.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "",
            ["draft"] = root.TryGetProperty("draft", out var dr) && dr.GetBoolean(),
            ["reviewers"] = reviewers,
        };
        var content = new StringContent(JsonSerializer.Serialize(fields), Encoding.UTF8, "application/json");
        var resp = await _bbHttp.PutAsync($"{repoPath}/pullrequests/{id}", content);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Set reviewers on PR {id} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement;
    }

    public async Task<JsonElement> UpdatePullRequestAsync(int id, string? title, string? description, bool? draft, string? destinationBranch = null)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";

        // Bitbucket's PUT requires title (and silently clears omitted fields like description),
        // so fetch the current PR and merge: only the explicitly-passed fields change.
        var getResp = await _bbHttp.GetAsync($"{repoPath}/pullrequests/{id}");
        if (!getResp.IsSuccessStatusCode)
        {
            var errBody = await getResp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Fetch pull request {id} failed ({(int)getResp.StatusCode} {getResp.ReasonPhrase}): {errBody}");
        }
        using var current = await JsonDocument.ParseAsync(await getResp.Content.ReadAsStreamAsync());
        var root = current.RootElement;

        var fields = new Dictionary<string, object?>
        {
            ["title"] = title ?? root.GetProperty("title").GetString(),
            ["description"] = description ?? (root.TryGetProperty("description", out var d) ? d.GetString() ?? "" : ""),
            ["draft"] = draft ?? (root.TryGetProperty("draft", out var dr) && dr.GetBoolean()),
        };
        // Retarget, e.g. once the branch a stacked PR was aimed at has itself merged.
        if (destinationBranch is not null)
            fields["destination"] = new { branch = new { name = destinationBranch } };

        var json = JsonSerializer.Serialize(fields);
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        var resp = await _bbHttp.PutAsync($"{repoPath}/pullrequests/{id}", content);
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"Update pull request {id} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }
        var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        return doc.RootElement;
    }

    // A single observation of a pipeline, for pipeline-watch.
    //
    // Bitbucket reports a pipeline parked on a manual gate as IN_PROGRESS with a
    // *pipeline-level* stage of PAUSED. That is the authoritative signal, so it
    // alone decides Paused. The steps are consulted only to name the gate, and
    // only once the pipeline already says it is paused.
    //
    // Do NOT infer a gate from "step trigger is manual and step state is PENDING":
    // every downstream manual step looks like that from the moment the pipeline
    // starts, so that test fires while the build is still compiling and the
    // deploy button is still greyed out.
    public async Task<PipelineWatchState?> GetPipelineStateAsync(int buildNumber)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var resp = await _bbHttp.GetAsync($"{repoPath}/pipelines/{buildNumber}");
        if (!resp.IsSuccessStatusCode) return null;   // transient; the caller retries

        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        if (!doc.RootElement.TryGetProperty("state", out var state)) return null;

        var name = state.TryGetProperty("name", out var n) ? n.GetString() : null;
        if (name is null) return null;

        string? Nested(string prop) =>
            state.TryGetProperty(prop, out var o) && o.ValueKind == JsonValueKind.Object &&
            o.TryGetProperty("name", out var v) ? v.GetString() : null;

        var stage = Nested("stage");
        var result = Nested("result");

        var paused = name is "PAUSED" or "HALTED"
                  || stage is "PAUSED" or "HALTED"
                  || result == "HALTED";

        var pausedStep = paused ? await FindPausedStepAsync(buildNumber) : null;

        return new PipelineWatchState(
            buildNumber, name, stage, result, pausedStep,
            paused, name == "COMPLETED");
    }

    // Name of the step sitting on the gate. The one waiting step carries a
    // step-level stage of PAUSED; later gates are still plain PENDING.
    private async Task<string?> FindPausedStepAsync(int buildNumber)
    {
        foreach (var step in await GetPipelineStepsAsync(buildNumber.ToString()))
        {
            if (!step.TryGetProperty("state", out var st)) continue;

            string? Nested(string prop) =>
                st.TryGetProperty(prop, out var o) && o.ValueKind == JsonValueKind.Object &&
                o.TryGetProperty("name", out var v) ? v.GetString() : null;

            var name = st.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (Nested("stage") is "PAUSED" or "HALTED"
                || name is "PAUSED" or "HALTED"
                || Nested("result") == "HALTED")
            {
                return step.TryGetProperty("name", out var sn) ? sn.GetString() : null;
            }
        }
        return null;
    }

    // Each step's state, result, start and duration; a running step is timed against now.
    public async Task<List<PipelineStepInfo>> GetPipelineStepInfosAsync(int buildNumber)
    {
        var now = DateTimeOffset.UtcNow;
        var steps = new List<PipelineStepInfo>();
        foreach (var step in await GetPipelineStepsAsync(buildNumber.ToString()))
        {
            var st = step.TryGetProperty("state", out var sv) ? sv : default;
            var state = st.ValueKind == JsonValueKind.Object && st.TryGetProperty("name", out var nm) ? nm.GetString() ?? "UNKNOWN" : "UNKNOWN";
            var result = st.ValueKind == JsonValueKind.Object && st.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.Object
                         && r.TryGetProperty("name", out var rn) ? rn.GetString() : null;
            DateTimeOffset? started = step.TryGetProperty("started_on", out var so) && so.ValueKind == JsonValueKind.String
                                      && DateTimeOffset.TryParse(so.GetString(), out var ts) ? ts : null;
            int? duration = state == "COMPLETED" && step.TryGetProperty("duration_in_seconds", out var sd) && sd.ValueKind == JsonValueKind.Number
                ? sd.GetInt32()
                : state == "IN_PROGRESS" && started is { } s0 ? (int)(now - s0).TotalSeconds : null;
            steps.Add(new PipelineStepInfo(
                step.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                state, result, started, duration));
        }
        return steps;
    }

    // One pipeline and its steps, for pipeline-steps. Each step carries its state, result, start
    // and duration (running steps are timed against now). The ETA compares this build's elapsed
    // time with the median duration of recent SUCCESSFUL builds started by the same selector --
    // a branch/PR build is compared with other branch/PR builds, a custom pipeline with earlier
    // runs of that same custom pipeline -- because the two differ by an order of magnitude.
    public async Task<PipelineStepsReport?> GetPipelineStepsReportAsync(int buildNumber)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var resp = await _bbHttp.GetAsync($"{repoPath}/pipelines/{buildNumber}");
        if (!resp.IsSuccessStatusCode) return null;

        using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
        var p = doc.RootElement;
        var now = DateTimeOffset.UtcNow;

        var (state, result) = StateAndResult(p);
        var created = Timestamp(p, "created_on");
        var elapsed = p.TryGetProperty("duration_in_seconds", out var d) && d.ValueKind == JsonValueKind.Number && state == "COMPLETED"
            ? d.GetInt32()
            : created is { } c ? (int)(now - c).TotalSeconds : (int?)null;
        var selector = SelectorKey(p);
        // A pull-request build names its branch in target.source; a branch or custom build in ref_name.
        var refName = !p.TryGetProperty("target", out var t) ? null
                    : t.TryGetProperty("source", out var src) ? src.GetString()
                    : t.TryGetProperty("ref_name", out var rn) ? rn.GetString()
                    : null;

        var steps = await GetPipelineStepInfosAsync(buildNumber);

        // Typical duration from recent successful runs of the same kind, this build excluded.
        var history = await GetPipelinesAsync(100);
        var durations = history.GetProperty("values").EnumerateArray()
            .Where(x => x.GetProperty("build_number").GetInt32() != buildNumber
                        && SelectorKey(x) == selector
                        && StateAndResult(x) is ("COMPLETED", "SUCCESSFUL")
                        && x.TryGetProperty("duration_in_seconds", out var xd) && xd.ValueKind == JsonValueKind.Number)
            .Select(x => x.GetProperty("duration_in_seconds").GetInt32())
            .Take(10)
            .OrderBy(x => x)
            .ToList();
        int? typical = durations.Count > 0 ? durations[durations.Count / 2] : null;
        int? eta = state != "COMPLETED" && typical is { } ty && elapsed is { } el ? Math.Max(0, ty - el) : null;

        return new PipelineStepsReport(
            buildNumber, refName, selector, state, result, created, elapsed,
            typical, durations.Count, eta, steps);

        static (string State, string? Result) StateAndResult(JsonElement e)
        {
            if (!e.TryGetProperty("state", out var st)) return ("UNKNOWN", null);
            var name = st.TryGetProperty("name", out var nm) ? nm.GetString() ?? "UNKNOWN" : "UNKNOWN";
            var res = st.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.Object
                      && r.TryGetProperty("name", out var rnm) ? rnm.GetString() : null;
            return (name, res);
        }

        static DateTimeOffset? Timestamp(JsonElement e, string prop) =>
            e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(v.GetString(), out var ts) ? ts : null;

        static string SelectorKey(JsonElement e)
        {
            if (!e.TryGetProperty("target", out var tg) || !tg.TryGetProperty("selector", out var sel)) return "default";
            var type = sel.TryGetProperty("type", out var ty) ? ty.GetString() : null;
            var pattern = sel.TryGetProperty("pattern", out var pt) ? pt.GetString() : null;
            return type == "custom" ? $"custom:{pattern}" : type ?? "default";
        }
    }

    // Bitbucket pages the steps endpoint (default 10, max 100) and a full deploy
    // pipeline can run to 45+ steps, so follow `next` -- a single page silently
    // hides every later step. Elements are cloned so they outlive the JsonDocument.
    private async Task<List<JsonElement>> GetPipelineStepsAsync(string pipelineRef)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var steps = new List<JsonElement>();
        var url = $"{repoPath}/pipelines/{Uri.EscapeDataString(pipelineRef)}/steps/?pagelen=100";
        while (url is not null)
        {
            var resp = await _bbHttp.GetAsync(url);
            resp.EnsureSuccessStatusCode();
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
            var root = doc.RootElement;
            foreach (var step in root.GetProperty("values").EnumerateArray())
                steps.Add(step.Clone());
            url = root.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        return steps;
    }

    // Pipelines newest first, optionally only those whose selector pattern (custom:NAME) contains
    // `selectorContains`. Scans at most `scanLimit` pipelines, since the repo history is long.
    public async Task<List<PipelineSummary>> ListPipelinesAsync(string? selectorContains, int limit, int scanLimit)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var found = new List<PipelineSummary>();
        string? url = $"{repoPath}/pipelines/?sort=-created_on&pagelen=100";
        int scanned = 0;
        while (url is not null && found.Count < limit && scanned < scanLimit)
        {
            var resp = await _bbHttp.GetAsync(url);
            resp.EnsureSuccessStatusCode();
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
            var root = doc.RootElement;
            foreach (var p in root.GetProperty("values").EnumerateArray())
            {
                scanned++;
                var target = p.GetProperty("target");
                var selector = target.TryGetProperty("selector", out var sel) && sel.TryGetProperty("pattern", out var pat) ? pat.GetString() : null;
                if (selectorContains is not null && (selector is null || !selector.Contains(selectorContains, StringComparison.OrdinalIgnoreCase)))
                    continue;
                var state = p.GetProperty("state");
                var result = state.TryGetProperty("result", out var r) && r.TryGetProperty("name", out var rn) ? rn.GetString() : null;
                found.Add(new PipelineSummary(
                    p.GetProperty("build_number").GetInt32(),
                    p.TryGetProperty("created_on", out var c) ? c.GetDateTimeOffset() : null,
                    p.TryGetProperty("creator", out var cr) && cr.TryGetProperty("display_name", out var dn) ? dn.GetString() : null,
                    target.TryGetProperty("ref_name", out var rf) ? rf.GetString() : null,
                    selector,
                    state.GetProperty("name").GetString() ?? "",
                    result));
                if (found.Count >= limit) break;
            }
            url = root.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        return found;
    }

    // The plain-text log of the first step of a build whose name contains `stepNameContains`.
    // Null when no step matches; an empty string when the step never produced a log.
    public async Task<string?> GetStepLogAsync(int buildNumber, string stepNameContains)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var steps = await GetPipelineStepsAsync(buildNumber.ToString());
        var step = steps.FirstOrDefault(s => (s.GetProperty("name").GetString() ?? "").Contains(stepNameContains, StringComparison.OrdinalIgnoreCase));
        if (step.ValueKind == JsonValueKind.Undefined)
            return null;

        // Same endpoint and Accept rule as GetPipelineFailureAsync's log fetch.
        var logReq = new HttpRequestMessage(HttpMethod.Get,
            $"{repoPath}/pipelines/{buildNumber}/steps/{Uri.EscapeDataString(step.GetProperty("uuid").GetString()!)}/log");
        logReq.Headers.Accept.Clear();
        logReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        var logResp = await _bbHttp.SendAsync(logReq);
        if (logResp.StatusCode == System.Net.HttpStatusCode.NotFound)
            return "";
        logResp.EnsureSuccessStatusCode();
        return await logResp.Content.ReadAsStringAsync();
    }

    // Bitbucket pages both endpoints, so follow `next`. Elements are cloned so they outlive the JsonDocument.
    private async Task<List<JsonElement>> GetAllBitbucketPagesAsync(string url)
    {
        var items = new List<JsonElement>();
        string? next = url;
        while (next is not null)
        {
            var resp = await _bbHttp.GetAsync(next);
            if (!resp.IsSuccessStatusCode)
            {
                var errBody = await resp.Content.ReadAsStringAsync();
                throw new HttpRequestException($"GET {next} failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
            }
            using var doc = await JsonDocument.ParseAsync(await resp.Content.ReadAsStreamAsync());
            var root = doc.RootElement;
            foreach (var item in root.GetProperty("values").EnumerateArray())
                items.Add(item.Clone());
            next = root.TryGetProperty("next", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
        }
        return items;
    }

    public async Task<List<string>> GetDeploymentEnvironmentNamesAsync()
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        return (await GetAllBitbucketPagesAsync($"{repoPath}/environments/?pagelen=100"))
            .Select(e => e.GetProperty("name").GetString() ?? "")
            .ToList();
    }

    // A deployment environment's variables, looked up by the environment's display name
    // (case-insensitive). Null when no environment has that name. Bitbucket never returns the
    // value of a secured variable, so Value is null for those -- nothing secret can be printed.
    public async Task<List<DeploymentVariable>?> GetDeploymentVariablesAsync(string environmentName)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var env = (await GetAllBitbucketPagesAsync($"{repoPath}/environments/?pagelen=100"))
            .FirstOrDefault(e => string.Equals(e.GetProperty("name").GetString(), environmentName, StringComparison.OrdinalIgnoreCase));
        if (env.ValueKind == JsonValueKind.Undefined)
            return null;

        var uuid = Uri.EscapeDataString(env.GetProperty("uuid").GetString()!);
        return (await GetAllBitbucketPagesAsync($"{repoPath}/deployments_config/environments/{uuid}/variables?pagelen=100"))
            .Select(v =>
            {
                var secured = v.TryGetProperty("secured", out var sec) && sec.ValueKind == JsonValueKind.True;
                var value = !secured && v.TryGetProperty("value", out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() : null;
                return new DeploymentVariable(v.GetProperty("key").GetString() ?? "", value, secured);
            })
            .OrderBy(v => v.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // Change the value of an EXISTING, non-secured deployment variable. Never creates a variable and
    // never touches a secured one (its old value cannot be read back, so the change could not be
    // shown or undone). Reads the value back after the PUT and reports what actually landed.
    public async Task<DeploymentVariableChange> SetDeploymentVariableAsync(string environmentName, string key, string newValue, bool dryRun)
    {
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var env = (await GetAllBitbucketPagesAsync($"{repoPath}/environments/?pagelen=100"))
            .FirstOrDefault(e => string.Equals(e.GetProperty("name").GetString(), environmentName, StringComparison.OrdinalIgnoreCase));
        if (env.ValueKind == JsonValueKind.Undefined)
            return new DeploymentVariableChange(DeploymentVariableOutcome.NoEnvironment, key, null, null);

        var envUuid = Uri.EscapeDataString(env.GetProperty("uuid").GetString()!);
        var variablesPath = $"{repoPath}/deployments_config/environments/{envUuid}/variables";
        var variable = (await GetAllBitbucketPagesAsync($"{variablesPath}?pagelen=100"))
            .FirstOrDefault(v => v.GetProperty("key").GetString() == key);
        if (variable.ValueKind == JsonValueKind.Undefined)
            return new DeploymentVariableChange(DeploymentVariableOutcome.NoVariable, key, null, null);
        if (variable.TryGetProperty("secured", out var sec) && sec.ValueKind == JsonValueKind.True)
            return new DeploymentVariableChange(DeploymentVariableOutcome.Secured, key, null, null);

        var oldValue = variable.TryGetProperty("value", out var val) && val.ValueKind == JsonValueKind.String ? val.GetString() : null;
        if (oldValue == newValue)
            return new DeploymentVariableChange(DeploymentVariableOutcome.Unchanged, key, oldValue, oldValue);
        if (dryRun)
            return new DeploymentVariableChange(DeploymentVariableOutcome.DryRun, key, oldValue, newValue);

        var varUuid = Uri.EscapeDataString(variable.GetProperty("uuid").GetString()!);
        var json = JsonSerializer.Serialize(new { key, value = newValue, secured = false });
        var resp = await _bbHttp.PutAsync($"{variablesPath}/{varUuid}", new StringContent(json, Encoding.UTF8, "application/json"));
        if (!resp.IsSuccessStatusCode)
        {
            var errBody = await resp.Content.ReadAsStringAsync();
            throw new HttpRequestException($"PUT variable '{key}' on '{environmentName}' failed ({(int)resp.StatusCode} {resp.ReasonPhrase}): {errBody}");
        }

        var readBack = (await GetDeploymentVariablesAsync(environmentName))?.FirstOrDefault(v => v.Key == key)?.Value;
        return new DeploymentVariableChange(
            readBack == newValue ? DeploymentVariableOutcome.Changed : DeploymentVariableOutcome.ReadBackMismatch,
            key, oldValue, readBack);
    }

    public async Task<PipelineFailure?> GetPipelineFailureAsync(string branch)
    {
        var data = await GetPipelinesAsync();
        string? pipelineUuid = null;
        int buildNumber = 0;

        foreach (var p in data.GetProperty("values").EnumerateArray())
        {
            var target = p.GetProperty("target");
            var refName = target.TryGetProperty("source", out var src) ? src.GetString()
                        : target.TryGetProperty("ref_name", out var rn) ? rn.GetString()
                        : null;

            if (refName != branch) continue;

            var state = p.GetProperty("state");
            if (state.GetProperty("name").GetString() != "COMPLETED") continue;
            if (state.GetProperty("result").GetProperty("name").GetString() != "FAILED") continue;

            pipelineUuid = p.GetProperty("uuid").GetString();
            buildNumber = p.GetProperty("build_number").GetInt32();
            break;
        }

        if (pipelineUuid is null) return null;

        // Get steps to find the failed one
        var repoPath = $"/2.0/repositories/{_config.BitbucketWorkspace}/{_config.BitbucketRepo}";
        var steps = await GetPipelineStepsAsync(pipelineUuid);

        string? failedStepUuid = null;
        string? failedStepName = null;

        foreach (var step in steps)
        {
            var state = step.GetProperty("state");
            if (state.GetProperty("name").GetString() == "COMPLETED" &&
                state.TryGetProperty("result", out var result) &&
                result.GetProperty("name").GetString() == "FAILED")
            {
                failedStepUuid = step.GetProperty("uuid").GetString();
                failedStepName = step.GetProperty("name").GetString();
                break;
            }
        }

        if (failedStepUuid is null) return null;

        // Get the log. This endpoint serves plain text and rejects the client-wide
        // default of Accept: application/json with 406, so ask for anything. It
        // answers with a 307 to a storage host; HttpClient follows that and drops
        // the Authorization header on the cross-host hop, which is what we want.
        var logReq = new HttpRequestMessage(HttpMethod.Get,
            $"{repoPath}/pipelines/{Uri.EscapeDataString(pipelineUuid)}/steps/{Uri.EscapeDataString(failedStepUuid)}/log");
        logReq.Headers.Accept.Clear();
        logReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));
        var logResp = await _bbHttp.SendAsync(logReq);
        logResp.EnsureSuccessStatusCode();
        var log = await logResp.Content.ReadAsStringAsync();

        // Extract error lines from the log
        var errors = log.Split('\n')
            .Where(l => l.Contains("error CS") || l.Contains("error TS"))
            .Select(l =>
            {
                // Extract "FileName.cs(line,col): error CSXXXX: message" from long Windows paths
                var errorIdx = l.IndexOf("): error ");
                if (errorIdx < 0) return l.Trim();

                // Walk backwards from "): error" to find the filename
                var pathPart = l[..errorIdx];
                var lastSlash = pathPart.LastIndexOf('\\');
                var fileName = lastSlash >= 0 ? pathPart[(lastSlash + 1)..] : pathPart;

                // Get the error message, strip the trailing [project.csproj] part
                var messagePart = l[(errorIdx + 2)..]; // skip ):
                var bracketIdx = messagePart.LastIndexOf(" [");
                if (bracketIdx >= 0) messagePart = messagePart[..bracketIdx];

                return $"{fileName}): {messagePart}".Trim();
            })
            .Distinct()
            .ToList();

        return new PipelineFailure(buildNumber, failedStepName!, errors);
    }
}

public partial class AtlassianClient
{
    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex BlankLinesRegex();

    [GeneratedRegex(@"<tr[^>]*>(.*?)</tr>", RegexOptions.Singleline)]
    private static partial Regex TableRowRegex();

    [GeneratedRegex(@"<t[hd][^>]*>(.*?)</t[hd]>", RegexOptions.Singleline)]
    private static partial Regex TableCellRegex();
}

public record IssueStatusInfo(string Status, string? StatusDate);
public record IssueSearchHit(string Key, string? Summary, string? Status, string? IssueType, string? Assignee);
// Start/End are Jira's ISO timestamps; a future sprint not yet scheduled has neither.
public record SprintInfo(int Id, string Name, string State, int BoardId, string BoardName, string? StartDate = null, string? EndDate = null, string? Goal = null);
public record PipelineStatus(string Status, int BuildNumber);
public record StatusChange(string At, string By, string From, string To);
public record FieldChange(string At, string By, string Field, string From, string To);
public record IssueLinkInfo(string Id, string Type, string Relation, string OtherKey);
public record IssueAttachment(string Id, string Filename, string MediaType, long Size, string Author, string Created);
public record DeploymentVariable(string Key, string? Value, bool Secured);
public record PipelineSummary(int BuildNumber, DateTimeOffset? CreatedOn, string? Creator, string? Ref, string? Selector, string State, string? Result);
public enum DeploymentVariableOutcome { Changed, Unchanged, DryRun, NoEnvironment, NoVariable, Secured, ReadBackMismatch }
public record DeploymentVariableChange(DeploymentVariableOutcome Outcome, string Key, string? OldValue, string? NewValue);
public record PipelineFailure(int BuildNumber, string StepName, List<string> Errors);
public record PipelineStepInfo(string Name, string State, string? Result, DateTimeOffset? StartedOn, int? DurationSeconds);
public record PipelineStepsReport(
    int BuildNumber, string? Branch, string Selector, string State, string? Result,
    DateTimeOffset? CreatedOn, int? ElapsedSeconds,
    int? TypicalSeconds, int TypicalSampleSize, int? EtaSeconds,
    List<PipelineStepInfo> Steps);
public record PipelineWatchState(
    int BuildNumber, string State, string? Stage, string? Result, string? PausedStep,
    bool Paused, bool Finished);
public record RepoPullRequest(int Id, string State, bool Draft, string Title, string Url, string Author, string? AuthorAccountId, string SourceBranch, string? UpdatedOn);
public record PullRequestInfo(int Id, string State, string Title, string Url, string SourceBranch, string? ClosedOn);
public record CommitBuildStatus(string Key, string? Name, string State, string? Url, string? UpdatedOn);
public record PullRequestDetail(
    int Id, string State, bool Draft, string Title, string Url,
    string Author, string? AuthorNickname, string? AuthorAccountId,
    string SourceBranch, string DestinationBranch, string HeadCommit, string? UpdatedOn,
    List<string> ApprovedBy, string Build, List<CommitBuildStatus> BuildStatuses,
    MergeQueueRun? MergeQueue);
public record MergeQueueRun(int BuildNumber, string Status, string? CreatedOn, string? QueuedBy);
public record PullRequestComment(int Id, string Author, string? CreatedOn, string? UpdatedOn, string? InlinePath, int? InlineLine, int? ParentId, string Text);
public record ConfluencePageMeta(string Id, string Title, string SpaceId, string Status, int VersionNumber, string? ParentId);
public record ConfluencePageCreated(string Id, string Title, string Status, string? WebUi, int? Version = null);
public record ConfluenceAttachment(string Id, string Title, string MediaType, string? DownloadLink);
public record ConfluenceSearchHit(string Id, string Title, string? SpaceContainer, string? Excerpt);
