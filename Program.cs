using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using AtlCli;

// --help is answered before config is read or any request is built, so it works in a fresh
// checkout with no credentials. It prints to STDOUT and exits 0: help is the thing the caller
// asked for, not a failure, and a tool that answers --help on stderr with a non-zero code is
// hostile to both `atl-cli ... --help | grep` and to an agent deciding whether a flag exists.
// PrintUsage keeps stderr/1 for the "you invoked this wrong" path, which IS a failure.
if (args.Any(a => a is "--help" or "-h"))
{
    return PrintHelp(args.Where(a => a is not ("--help" or "-h")).ToArray());
}

// User secrets hold the durable per-developer setup; environment variables override
// them per invocation, so a single install can target more than one repo or workspace.
// Standard .NET binding applies: Atlassian__BitbucketRepo=skills atl-cli bb pr-create ...
var config = new ConfigurationBuilder()
    .AddUserSecrets<AtlassianConfig>()
    .AddEnvironmentVariables()
    .Build();

var atlConfig = new AtlassianConfig();
config.GetSection("Atlassian").Bind(atlConfig);

if (string.IsNullOrEmpty(atlConfig.Email) || string.IsNullOrEmpty(atlConfig.JiraBaseUrl))
{
    Console.Error.WriteLine("Missing user-secrets. See README.md for setup instructions.");
    return 1;
}

var asCurl = args.Contains("--as-curl");
var filteredArgs = args.Where(a => a != "--as-curl").ToArray();

var client = new AtlassianClient(atlConfig, asCurl);

if (filteredArgs.Length == 0)
{
    PrintUsage();
    return 1;
}

var command = filteredArgs[0].ToLower();

try
{
    return command switch
    {
        "jira" => await HandleJira(filteredArgs[1..]),
        "bb" => await HandleBitbucket(filteredArgs[1..]),
        "wiki" => await HandleWiki(filteredArgs[1..]),
        _ => PrintUsage()
    };
}
catch (HttpRequestException ex)
{
    Console.Error.WriteLine($"API error: {ex.Message}");
    return 1;
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine($"Invalid input: {ex.Message}");
    return 1;
}
catch (InvalidOperationException ex)
{
    Console.Error.WriteLine($"Configuration error: {ex.Message}");
    return 1;
}

async Task<int> HandleJira(string[] args)
{
    if (args.Length == 0) return PrintUsage();

    var sub = args[0].ToLower();
    var rest = args[1..];

    switch (sub)
    {
        case "status" when rest.Length > 0:
            var statuses = await client.GetIssueStatusesAsync(rest);
            Console.WriteLine(JsonSerializer.Serialize(statuses));
            return 0;

        case "issue" when rest.Length >= 1:
        {
            var issue = await client.GetIssueAsync(rest[0]);
            if (!rest.Contains("--text"))
            {
                Console.WriteLine(JsonSerializer.Serialize(issue, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            var el = JsonDocument.Parse(issue!.ToJsonString()).RootElement;
            var fields = el.GetProperty("fields");
            string? Field(string name) =>
                fields.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object
                && v.TryGetProperty("name", out var nm) ? nm.GetString() : null;

            Console.WriteLine($"# {rest[0]}  {(fields.TryGetProperty("summary", out var sm) ? sm.GetString() : null)}");
            Console.WriteLine($"_{Field("issuetype")} · {Field("status")} · {Field("priority")}_");

            if (fields.TryGetProperty("description", out var desc) && desc.ValueKind == JsonValueKind.Object)
                Console.WriteLine("\n" + Adf.ToMarkdown(desc));

            if (fields.TryGetProperty("comment", out var cw) && cw.ValueKind == JsonValueKind.Object
                && cw.TryGetProperty("comments", out var cs) && cs.ValueKind == JsonValueKind.Array)
                foreach (var cm in cs.EnumerateArray())
                {
                    var who = cm.TryGetProperty("author", out var au) && au.TryGetProperty("displayName", out var dn)
                        ? dn.GetString() : "?";
                    var when = cm.TryGetProperty("created", out var cr) ? cr.GetString()?[..10] : "";
                    Console.WriteLine($"\n--- comment · {who} · {when}\n");
                    if (cm.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object)
                        Console.WriteLine(Adf.ToMarkdown(body));
                }

            // Images do not survive the markdown rendering, so say they are there to fetch.
            if (fields.TryGetProperty("attachment", out var av) && av.ValueKind == JsonValueKind.Array && av.GetArrayLength() > 0)
            {
                Console.WriteLine($"\n--- attachments (atl-cli jira download {rest[0]} --all DIR)\n");
                foreach (var a in av.EnumerateArray())
                    Console.WriteLine($"- {(a.TryGetProperty("filename", out var afn) ? afn.GetString() : "?")}  (id {(a.TryGetProperty("id", out var aid) ? aid.GetString() : "?")})");
            }
            return 0;
        }

        case "sprint" when rest.Length >= 1:
            {
                // --list takes a project key; the other forms take an issue key and
                // derive the project from its prefix.
                if (rest[0] == "--list" && rest.Length >= 2)
                {
                    var listed = await client.GetSprintsAsync(rest[1].Split('-')[0]);
                    Console.WriteLine(JsonSerializer.Serialize(listed, new JsonSerializerOptions { WriteIndented = true }));
                    return 0;
                }

                string issueKey = rest[0];
                int sprintId = 0;
                bool current = false;
                for (int i = 1; i < rest.Length; i++)
                {
                    if (rest[i] == "--id" && i + 1 < rest.Length && int.TryParse(rest[i + 1], out int sid)) { sprintId = sid; i++; }
                    else if (rest[i] == "--current") current = true;
                }

                if (current)
                {
                    var active = (await client.GetSprintsAsync(issueKey.Split('-')[0], "active")).FirstOrDefault();
                    if (active is null)
                    {
                        Console.Error.WriteLine("No active sprint found for this project.");
                        return 1;
                    }
                    sprintId = active.Id;
                    Console.Error.WriteLine($"active sprint: {active.Name} (id {active.Id}, board {active.BoardName})");
                }

                if (sprintId == 0)
                {
                    Console.Error.WriteLine("Usage: atl-cli jira sprint KEY --current | --id N  |  atl-cli jira sprint --list PROJ");
                    return 1;
                }

                await client.AddIssueToSprintAsync(sprintId, issueKey);
                Console.WriteLine($"{issueKey} -> sprint {sprintId}");
                return 0;
            }

        case "search" when rest.Length >= 1:
            {
                string jql = rest[0];
                int limit = 25;
                string? searchFields = null;
                for (int i = 1; i < rest.Length; i++)
                {
                    if (rest[i] == "--limit" && i + 1 < rest.Length && int.TryParse(rest[i + 1], out int n)) { limit = n; i++; }
                    else if (rest[i] == "--fields" && i + 1 < rest.Length) searchFields = rest[++i];
                }
                var found = await client.SearchIssuesAsync(jql, limit, searchFields);
                Console.WriteLine(JsonSerializer.Serialize(found, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

        case "transition" when rest.Length == 2:
            await client.TransitionIssueAsync(rest[0], rest[1]);
            Console.WriteLine($"{rest[0]} -> {rest[1]}");
            return 0;

        case "create":
        {
            string? project = null, type = null, summary = null, assignee = null;
            for (int i = 0; i < rest.Length; i++)
            {
                switch (rest[i])
                {
                    case "--project" when i + 1 < rest.Length: project = rest[++i]; break;
                    case "--type" when i + 1 < rest.Length: type = rest[++i]; break;
                    case "--summary" when i + 1 < rest.Length: summary = rest[++i]; break;
                    case "--assignee" when i + 1 < rest.Length: assignee = rest[++i]; break;
                }
            }
            if (project is null || type is null || summary is null)
            {
                Console.Error.WriteLine("Usage: atl-cli jira create --project KEY --type Task --summary \"...\" [--assignee @me]");
                return 1;
            }
            var created = await client.CreateIssueAsync(project, type, summary, assignee);
            Console.WriteLine(JsonSerializer.Serialize(created, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        case "comments" when rest.Length >= 1:
        {
            var comments = await client.GetIssueCommentsAsync(rest[0]);
            Console.WriteLine(JsonSerializer.Serialize(comments, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        case "comment-edit" when rest.Length >= 2:
        {
            const string editUsage = "Usage: atl-cli jira comment-edit KEY ID \"text\"  |  --body-file FILE (plain text)  |  --md-file FILE (markdown)  |  --adf-file FILE (raw ADF JSON)   (replaces the body; ID comes from jira comments)";
            var key = rest[0];
            var commentId = rest[1];
            string? adfJson = null;
            for (int i = 2; i < rest.Length; i++)
            {
                if (rest[i] == "--body-file" && i + 1 < rest.Length)
                {
                    var file = rest[++i];
                    if (!File.Exists(file)) { Console.Error.WriteLine($"Body file not found: {file}"); return 1; }
                    adfJson = AtlassianClient.PlainTextToAdfJson(await File.ReadAllTextAsync(file));
                }
                else if (rest[i] == "--adf-file" && i + 1 < rest.Length)
                {
                    var file = rest[++i];
                    if (!File.Exists(file)) { Console.Error.WriteLine($"ADF file not found: {file}"); return 1; }
                    adfJson = await File.ReadAllTextAsync(file);
                }
                else if (rest[i] == "--md-file" && i + 1 < rest.Length)
                {
                    var file = rest[++i];
                    if (!File.Exists(file)) { Console.Error.WriteLine($"Markdown file not found: {file}"); return 1; }
                    adfJson = Adf.FromMarkdown(await File.ReadAllTextAsync(file));
                }
                else if (!rest[i].StartsWith("--") && rest[i].Length > 0)
                {
                    adfJson ??= AtlassianClient.PlainTextToAdfJson(rest[i]);
                }
            }

            if (adfJson is null)
            {
                Console.Error.WriteLine(editUsage);
                return 1;
            }

            var edited = await client.UpdateIssueCommentAdfAsync(key, commentId, adfJson);
            Console.WriteLine(JsonSerializer.Serialize(edited, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        case "delete" when rest.Length >= 1:
        {
            var key = rest[0];
            var confirmed = rest.Skip(1).Any(a => a == "--yes");

            // Deleting an issue cannot be undone and Jira keeps no trash, so a bare invocation reports
            // what would go and changes nothing. Closing it (a transition) is the reversible alternative.
            if (!confirmed)
            {
                var issue = await client.GetIssueAsync(key);
                var f = issue["fields"];
                Console.WriteLine($"Would delete {key}");
                Console.WriteLine($"  summary:  {f?["summary"]?.GetValue<string>()}");
                Console.WriteLine($"  status:   {f?["status"]?["name"]?.GetValue<string>()}");
                Console.WriteLine($"  assignee: {f?["assignee"]?["displayName"]?.GetValue<string>() ?? "unassigned"}");
                Console.WriteLine($"Nothing changed. Re-run with --yes to delete it.");
                return 1;
            }

            await client.DeleteIssueAsync(key);
            Console.WriteLine($"{key} deleted");
            return 0;
        }

        case "comment-delete" when rest.Length >= 2:
        {
            var key = rest[0];
            var commentId = rest[1];
            var confirmed = rest.Skip(2).Any(a => a == "--yes");

            // Deleting a comment cannot be undone and Jira keeps no trash, so a bare invocation
            // reports what would go and changes nothing. Printing the author, the date and the
            // opening line is what makes the id checkable -- an id alone is impossible to verify.
            if (!confirmed)
            {
                var listed = await client.GetIssueCommentsAsync(key);
                JsonElement? match = null;
                if (listed.TryGetProperty("comments", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in arr.EnumerateArray())
                    {
                        if (c.TryGetProperty("id", out var idEl) && idEl.GetString() == commentId) { match = c; break; }
                    }
                }

                if (match is null)
                {
                    Console.Error.WriteLine($"No comment {commentId} on {key}. Run: atl-cli jira comments {key}");
                    return 1;
                }

                var author = match.Value.TryGetProperty("author", out var a) && a.TryGetProperty("displayName", out var dn)
                    ? dn.GetString() : "unknown";
                var created = match.Value.TryGetProperty("created", out var cr) ? cr.GetString() : "unknown";
                var preview = match.Value.TryGetProperty("body", out var b) ? Adf.ToMarkdown(b) : string.Empty;
                preview = preview.Replace("\r", " ").Replace("\n", " ").Trim();
                if (preview.Length > 120) { preview = preview[..120] + "..."; }

                Console.WriteLine($"Would delete comment {commentId} on {key}");
                Console.WriteLine($"  author:  {author}");
                Console.WriteLine($"  created: {created}");
                Console.WriteLine($"  starts:  {preview}");
                Console.WriteLine();
                Console.WriteLine("This cannot be undone. Re-run with --yes to delete it.");
                return 1;
            }

            Console.WriteLine(await client.DeleteIssueCommentAsync(key, commentId));
            return 0;
        }

        case "comment" when rest.Length >= 2:
        {
            var key = rest[0];
            string? text = null;
            string? adfFile = null;
            string? adfJsonFromMd = null;
            for (int i = 1; i < rest.Length; i++)
            {
                if (rest[i] == "--body-file" && i + 1 < rest.Length)
                {
                    var file = rest[++i];
                    if (!File.Exists(file)) { Console.Error.WriteLine($"Body file not found: {file}"); return 1; }
                    text = await File.ReadAllTextAsync(file);
                }
                else if (rest[i] == "--adf-file" && i + 1 < rest.Length)
                {
                    adfFile = rest[++i];
                    if (!File.Exists(adfFile)) { Console.Error.WriteLine($"ADF file not found: {adfFile}"); return 1; }
                }
                else if (rest[i] == "--md-file" && i + 1 < rest.Length)
                {
                    var mdPath = rest[++i];
                    if (!File.Exists(mdPath)) { Console.Error.WriteLine($"Markdown file not found: {mdPath}"); return 1; }
                    adfJsonFromMd = Adf.FromMarkdown(await File.ReadAllTextAsync(mdPath));
                }
                else if (!rest[i].StartsWith("--"))
                {
                    text ??= rest[i];
                }
            }

            JsonElement posted;
            if (adfJsonFromMd is not null)
            {
                posted = await client.CreateCommentAdfAsync(key, adfJsonFromMd);
            }
            else if (adfFile is not null)
            {
                var adfJson = await File.ReadAllTextAsync(adfFile);
                posted = await client.CreateCommentAdfAsync(key, adfJson);
            }
            else if (!string.IsNullOrEmpty(text))
            {
                posted = await client.CreateCommentAsync(key, text);
            }
            else
            {
                Console.Error.WriteLine("Usage: atl-cli jira comment KEY \"text\"  |  KEY --body-file FILE (plain text)  |  KEY --adf-file FILE (raw ADF JSON)");
                return 1;
            }
            Console.WriteLine(JsonSerializer.Serialize(posted, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        case "attach" when rest.Length >= 2:
        {
            var key = rest[0];
            var files = rest.Skip(1).Where(a => !a.StartsWith("--")).ToArray();
            if (files.Length == 0)
            {
                Console.Error.WriteLine("Usage: atl-cli jira attach KEY FILE [FILE ...]");
                return 1;
            }

            var missing = files.Where(f => !File.Exists(f)).ToArray();
            if (missing.Length > 0)
            {
                // Checked up front so a typo in the third of three files does not leave the first two
                // already attached, which would have to be undone by hand in the browser.
                foreach (var f in missing) Console.Error.WriteLine($"File not found: {f}");
                return 1;
            }

            var attached = new List<JsonElement>();
            foreach (var file in files)
            {
                var result = await client.AttachToIssueAsync(key, file);
                foreach (var a in result.EnumerateArray()) attached.Add(a);
            }

            foreach (var a in attached)
            {
                var filename = a.TryGetProperty("filename", out var fn) ? fn.GetString() : "(unnamed)";
                var id = a.TryGetProperty("id", out var i) ? i.GetString() : "?";
                var size = a.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                Console.WriteLine($"{key} <- {filename}  (id {id}, {size} bytes)");
            }
            return 0;
        }

        case "describe" when rest.Length >= 2:
        {
            var key = rest[0];
            string? text = null;
            string? adfFile = null;
            string? adfJsonFromMd = null;
            for (int i = 1; i < rest.Length; i++)
            {
                if (rest[i] == "--body-file" && i + 1 < rest.Length)
                {
                    var file = rest[++i];
                    if (!File.Exists(file)) { Console.Error.WriteLine($"Body file not found: {file}"); return 1; }
                    text = await File.ReadAllTextAsync(file);
                }
                else if (rest[i] == "--adf-file" && i + 1 < rest.Length)
                {
                    adfFile = rest[++i];
                    if (!File.Exists(adfFile)) { Console.Error.WriteLine($"ADF file not found: {adfFile}"); return 1; }
                }
                else if (rest[i] == "--md-file" && i + 1 < rest.Length)
                {
                    var mdPath = rest[++i];
                    if (!File.Exists(mdPath)) { Console.Error.WriteLine($"Markdown file not found: {mdPath}"); return 1; }
                    adfJsonFromMd = Adf.FromMarkdown(await File.ReadAllTextAsync(mdPath));
                }
                else if (!rest[i].StartsWith("--"))
                {
                    text ??= rest[i];
                }
            }

            if (adfJsonFromMd is not null)
            {
                await client.SetDescriptionAdfAsync(key, adfJsonFromMd);
            }
            else if (adfFile is not null)
            {
                var adfJson = await File.ReadAllTextAsync(adfFile);
                await client.SetDescriptionAdfAsync(key, adfJson);
            }
            else if (text is not null)
            {
                await client.SetDescriptionAsync(key, text);
            }
            else
            {
                Console.Error.WriteLine("Usage: atl-cli jira describe KEY \"text\"  |  KEY --body-file FILE (plain text)  |  KEY --adf-file FILE (raw ADF JSON)");
                return 1;
            }
            Console.WriteLine($"{key} description updated");
            return 0;
        }

        case "label" when rest.Length >= 2:
        {
            var keys = new List<string>();
            var add = new List<string>();
            var remove = new List<string>();
            for (int i = 0; i < rest.Length; i++)
            {
                if (rest[i] == "--add" && i + 1 < rest.Length) add.Add(rest[++i]);
                else if (rest[i] == "--remove" && i + 1 < rest.Length) remove.Add(rest[++i]);
                else if (!rest[i].StartsWith("--")) keys.Add(rest[i]);
            }

            // Jira rejects a label containing whitespace with an opaque 400; say why up front.
            if (keys.Count == 0 || add.Count + remove.Count == 0 || add.Concat(remove).Any(l => l.Any(char.IsWhiteSpace)))
            {
                Console.Error.WriteLine("Usage: atl-cli jira label KEY [KEY ...] --add LABEL [--remove LABEL]   (labels cannot contain spaces)");
                return 1;
            }

            foreach (var key in keys)
            {
                await client.UpdateLabelsAsync(key, add, remove);
                Console.WriteLine($"{key} labels updated");
            }
            return 0;
        }

        case "assign" when rest.Length >= 2:
        {
            var key = rest[0];
            var who = rest[1];
            await client.SetAssigneeAsync(key, who == "--none" ? null : who);
            Console.WriteLine(who == "--none" ? $"{key} unassigned" : $"{key} assigned to {who}");
            return 0;
        }

        case "type" when rest.Length >= 2:
        {
            var key = rest[0];
            var typeName = rest[1];
            await client.SetIssueTypeAsync(key, typeName);
            Console.WriteLine($"{key} issue type -> {typeName}");
            return 0;
        }

        case "priority" when rest.Length >= 1:
        {
            var names = await client.GetPriorityNamesAsync();
            if (rest[0] == "--list") { foreach (var n in names) Console.WriteLine(n); return 0; }
            if (rest.Length < 2)
            {
                Console.Error.WriteLine("Usage: atl-cli jira priority KEY NAME  |  atl-cli jira priority --list");
                return 1;
            }

            var key = rest[0];
            var wanted = string.Join(' ', rest.Skip(1));
            // Accept an unambiguous prefix ("High" for "High - A"), so the caller need not know the
            // instance's exact spelling; an exact match always wins.
            var match = names.FirstOrDefault(n => n.Equals(wanted, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                var prefixed = names.Where(n => n.StartsWith(wanted, StringComparison.OrdinalIgnoreCase)).ToList();
                if (prefixed.Count != 1)
                {
                    Console.Error.WriteLine($"No single priority matches \"{wanted}\". Known: {string.Join(", ", names)}");
                    return 1;
                }
                match = prefixed[0];
            }

            await client.SetPriorityAsync(key, match);
            Console.WriteLine($"{key} priority -> {match}");
            return 0;
        }

        case "summary" when rest.Length >= 2:
        {
            var key = rest[0];
            string? text = null;
            for (int i = 1; i < rest.Length; i++)
            {
                if (rest[i] == "--body-file" && i + 1 < rest.Length)
                {
                    var file = rest[++i];
                    if (!File.Exists(file)) { Console.Error.WriteLine($"Body file not found: {file}"); return 1; }
                    // Summary is single-line; trim any trailing newline the file carries.
                    text = (await File.ReadAllTextAsync(file)).Trim();
                }
                else if (!rest[i].StartsWith("--"))
                {
                    text ??= rest[i];
                }
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                Console.Error.WriteLine("Usage: atl-cli jira summary KEY \"new title\"  |  KEY --body-file FILE");
                return 1;
            }

            await client.SetSummaryAsync(key, text);
            Console.WriteLine($"{key} summary updated");
            return 0;
        }

        case "link" when rest.Length >= 2:
        {
            var fromKey = rest[0];
            var toKey = rest[1];
            string linkType = "Relates";
            for (int i = 2; i < rest.Length; i++)
            {
                if (rest[i] == "--type" && i + 1 < rest.Length) linkType = rest[++i];
            }
            await client.LinkIssuesAsync(fromKey, toKey, linkType);
            Console.WriteLine($"{fromKey} {linkType} {toKey}");
            return 0;
        }

        case "attachments" when rest.Length == 1:
        {
            var atts = await client.ListIssueAttachmentsAsync(rest[0]);
            Console.WriteLine(JsonSerializer.Serialize(atts, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        // Saves an issue's attachments locally. PATTERN is an attachment id or a case-insensitive
        // piece of the filename; --all takes every one.
        case "download" when rest.Length >= 2:
        {
            var key = rest[0];
            var pattern = rest[1];
            var outDir = rest.Length >= 3 && !rest[2].StartsWith("--") ? rest[2] : ".";
            var all = pattern == "--all";

            var atts = await client.ListIssueAttachmentsAsync(key);
            var wanted = atts.Where(a => all || a.Id == pattern
                || a.Filename.Contains(pattern, StringComparison.OrdinalIgnoreCase)).ToList();
            if (wanted.Count == 0)
            {
                Console.Error.WriteLine($"No attachment on {key} matches '{pattern}' ({atts.Count} on the issue).");
                return 1;
            }

            Directory.CreateDirectory(outDir);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in wanted)
            {
                // The filename comes from the server, so keep only its last segment. Jira allows two
                // attachments with the same name on one issue; the id keeps the second from
                // overwriting the first.
                var name = Path.GetFileName(a.Filename);
                if (string.IsNullOrEmpty(name)) name = a.Id;
                if (!used.Add(name)) { name = $"{a.Id}-{name}"; used.Add(name); }
                var local = Path.Combine(outDir, name);
                await client.DownloadIssueAttachmentAsync(a.Id, local);
                Console.WriteLine(local);
            }
            return 0;
        }

        case "history" when rest.Length == 1:
        {
            var history = await client.GetStatusHistoryAsync(rest[0]);
            Console.WriteLine(JsonSerializer.Serialize(history, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        // Every field change (sprint, assignee, labels, fix version...), not only status.
        // --field narrows to one field, matched case-insensitively against Jira's field name.
        case "history" when rest.Length >= 2 && rest[1] == "--all":
        {
            var fieldIdx = Array.IndexOf(rest, "--field");
            var field = fieldIdx >= 0 && fieldIdx + 1 < rest.Length ? rest[fieldIdx + 1] : null;
            var history = (await client.GetFieldHistoryAsync(rest[0]))
                .Where(c => field is null || string.Equals(c.Field, field, StringComparison.OrdinalIgnoreCase))
                .ToList();
            Console.WriteLine(JsonSerializer.Serialize(history, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        case "links" when rest.Length == 1:
        {
            var links = await client.GetIssueLinksAsync(rest[0]);
            Console.WriteLine(JsonSerializer.Serialize(links, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        // Removes one link by its id (from `jira links`). Deleting a link removes it from both issues.
        case "unlink" when rest.Length == 1:
        {
            await client.DeleteIssueLinkAsync(rest[0]);
            Console.WriteLine($"link {rest[0]} removed");
            return 0;
        }

        case "points" when rest.Length == 2:
        {
            var key = rest[0];
            if (!decimal.TryParse(rest[1], out var points))
            {
                Console.Error.WriteLine("Usage: atl-cli jira points PROJ-101 <number>");
                return 1;
            }
            await client.SetStoryPointsAsync(key, points);
            Console.WriteLine($"{key} story points -> {points}");
            return 0;
        }

        default:
            return PrintUsage();
    }
}

async Task<int> HandleBitbucket(string[] args)
{
    if (args.Length == 0) return PrintUsage();

    var sub = args[0].ToLower();
    var rest = args[1..];

    switch (sub)
    {
        case "pipeline" when rest.Length > 0:
            var statuses = await client.GetPipelineStatusesAsync(rest);
            Console.WriteLine(JsonSerializer.Serialize(statuses));
            return 0;

        case "pr" when rest.Length >= 1:
            var prBranch = rest[0];
            string? prState = null;
            for (int i = 1; i < rest.Length; i++)
            {
                if (rest[i] == "--state" && i + 1 < rest.Length) { prState = rest[++i]; }
                else if (rest[i].StartsWith("--state=")) { prState = rest[i].Substring("--state=".Length); }
            }
            var prs = await client.GetPullRequestsAsync(prBranch, prState);
            Console.WriteLine(JsonSerializer.Serialize(prs, new JsonSerializerOptions { WriteIndented = true }));
            return 0;

        case "prs":
        {
            string? prsState = null; int prsLimit = 50;
            for (int i = 0; i < rest.Length; i++)
            {
                if (rest[i] == "--state" && i + 1 < rest.Length) prsState = rest[++i];
                else if (rest[i].StartsWith("--state=")) prsState = rest[i].Substring("--state=".Length);
                else if (rest[i] == "--limit" && i + 1 < rest.Length && int.TryParse(rest[++i], out var l)) prsLimit = l;
            }
            var repoPrs = await client.GetRepoPullRequestsAsync(prsState, prsLimit);
            Console.WriteLine(JsonSerializer.Serialize(repoPrs, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        case "upload" when rest.Length >= 1:
        {
            var files = rest.Where(a => !a.StartsWith("--")).ToArray();
            if (files.Length == 0)
            {
                Console.Error.WriteLine("Usage: atl-cli bb upload FILE [FILE ...]   (uploads to repo Downloads, prints the URLs)");
                return 1;
            }

            var missing = files.Where(f => !File.Exists(f)).ToArray();
            if (missing.Length > 0)
            {
                foreach (var f in missing) Console.Error.WriteLine($"File not found: {f}");
                return 1;
            }

            foreach (var file in files)
            {
                var url = await client.UploadDownloadAsync(file);
                // Print the markdown too: the whole reason to upload here is to paste a picture into
                // a PR description, and that needs the image form, not the bare link.
                Console.WriteLine(url);
                Console.WriteLine($"![{Path.GetFileNameWithoutExtension(file)}]({url})");
            }
            return 0;
        }

        case "pr-get" when rest.Length >= 1:
        {
            if (!int.TryParse(rest[0], out int getPrId))
            {
                Console.Error.WriteLine("Usage: atl-cli bb pr-get PR_ID   (PR details + head-commit build status as JSON)");
                return 1;
            }
            var detail = await client.GetPullRequestAsync(getPrId);
            Console.WriteLine(JsonSerializer.Serialize(detail, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        case "pr-body" when rest.Length >= 1:
        {
            if (!int.TryParse(rest[0], out int bodyPrId))
            {
                Console.Error.WriteLine("Usage: atl-cli bb pr-body PR_ID   (prints the PR's current description to stdout)");
                return 1;
            }
            var body = await client.GetPullRequestBodyAsync(bodyPrId);
            Console.WriteLine(body);
            return 0;
        }

        case "pr-create":
        {
            string? source = null, dest = "develop", title = null, description = null;
            bool draft = false;
            for (int i = 0; i < rest.Length; i++)
            {
                switch (rest[i])
                {
                    case "--source" when i + 1 < rest.Length: source = rest[++i]; break;
                    case "--dest" when i + 1 < rest.Length: dest = rest[++i]; break;
                    case "--title" when i + 1 < rest.Length: title = rest[++i]; break;
                    case "--description" when i + 1 < rest.Length: description = rest[++i]; break;
                    case "--description-file" when i + 1 < rest.Length:
                    {
                        var file = rest[++i];
                        if (!File.Exists(file)) { Console.Error.WriteLine($"Description file not found: {file}"); return 1; }
                        description = await File.ReadAllTextAsync(file);
                        break;
                    }
                    case "--draft": draft = true; break;
                }
            }
            if (source is null || title is null)
            {
                Console.Error.WriteLine("Usage: atl-cli bb pr-create --source BRANCH --title \"...\" [--dest develop] [--description \"...\" | --description-file FILE] [--draft]");
                return 1;
            }
            var created = await client.CreatePullRequestAsync(source, dest, title, description, draft);
            Console.WriteLine(JsonSerializer.Serialize(created, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        case "pr-edit" when rest.Length >= 1:
        {
            if (!int.TryParse(rest[0], out int prId))
            {
                Console.Error.WriteLine("Usage: atl-cli bb pr-edit PR_ID [--title \"...\"] [--description \"...\" | --description-file FILE] [--draft true|false] [--dest BRANCH]");
                return 1;
            }
            string? editTitle = null, editDescription = null, editDest = null;
            bool? editDraft = null;
            for (int i = 1; i < rest.Length; i++)
            {
                switch (rest[i])
                {
                    case "--title" when i + 1 < rest.Length: editTitle = rest[++i]; break;
                    case "--description" when i + 1 < rest.Length: editDescription = rest[++i]; break;
                    case "--description-file" when i + 1 < rest.Length:
                    {
                        var file = rest[++i];
                        if (!File.Exists(file)) { Console.Error.WriteLine($"Description file not found: {file}"); return 1; }
                        editDescription = await File.ReadAllTextAsync(file);
                        break;
                    }
                    case "--draft" when i + 1 < rest.Length && bool.TryParse(rest[i + 1], out var dv): editDraft = dv; i++; break;
                    case "--dest" when i + 1 < rest.Length: editDest = rest[++i]; break;
                }
            }
            var updated = await client.UpdatePullRequestAsync(prId, editTitle, editDescription, editDraft, editDest);
            Console.WriteLine(JsonSerializer.Serialize(updated, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        case "pr-comments" when rest.Length >= 1:
        {
            if (!int.TryParse(rest[0], out int listPrId))
            {
                Console.Error.WriteLine("Usage: atl-cli bb pr-comments PR_ID   (lists a PR's comments — general and inline — as JSON)");
                return 1;
            }
            var comments = await client.GetPullRequestCommentsAsync(listPrId);
            Console.WriteLine(JsonSerializer.Serialize(comments, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        case "pr-comment" when rest.Length >= 1:
        {
            if (!int.TryParse(rest[0], out int commentPrId))
            {
                Console.Error.WriteLine("Usage: atl-cli bb pr-comment PR_ID \"text\" | --body-file FILE [--parent COMMENT_ID] [--file PATH [--line N] [--old]]");
                return 1;
            }
            string? commentText = null;
            int? parentId = null;
            string? inlinePath = null;
            int? inlineLine = null;
            bool oldSide = false;
            for (int i = 1; i < rest.Length; i++)
            {
                switch (rest[i])
                {
                    case "--body-file" when i + 1 < rest.Length:
                    {
                        var file = rest[++i];
                        if (!File.Exists(file)) { Console.Error.WriteLine($"Body file not found: {file}"); return 1; }
                        commentText = await File.ReadAllTextAsync(file);
                        break;
                    }
                    case "--parent" when i + 1 < rest.Length && int.TryParse(rest[i + 1], out var pv): parentId = pv; i++; break;
                    case "--file" when i + 1 < rest.Length: inlinePath = rest[++i]; break;
                    case "--line" when i + 1 < rest.Length && int.TryParse(rest[i + 1], out var lv): inlineLine = lv; i++; break;
                    case "--old": oldSide = true; break;
                    default:
                        if (!rest[i].StartsWith("--")) commentText = rest[i];
                        break;
                }
            }
            if (string.IsNullOrWhiteSpace(commentText))
            {
                Console.Error.WriteLine("Usage: atl-cli bb pr-comment PR_ID \"text\" | --body-file FILE [--parent COMMENT_ID] [--file PATH [--line N] [--old]]");
                return 1;
            }
            if (inlineLine is not null && inlinePath is null)
            {
                Console.Error.WriteLine("--line needs --file PATH (repo-relative)");
                return 1;
            }
            var posted = await client.PostPullRequestCommentAsync(commentPrId, commentText, parentId, inlinePath, inlineLine, oldSide);
            Console.WriteLine(JsonSerializer.Serialize(posted, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        case "pr-comment-edit" when rest.Length >= 2:
        {
            const string editUsage = "Usage: atl-cli bb pr-comment-edit PR_ID COMMENT_ID \"text\" | --body-file FILE   (replaces the body; COMMENT_ID comes from pr-comments)";
            if (!int.TryParse(rest[0], out int editPrId) || !int.TryParse(rest[1], out int editCommentId))
            {
                Console.Error.WriteLine(editUsage);
                return 1;
            }
            string? editText = null;
            for (int i = 2; i < rest.Length; i++)
            {
                if (rest[i] == "--body-file" && i + 1 < rest.Length)
                {
                    var file = rest[++i];
                    if (!File.Exists(file)) { Console.Error.WriteLine($"Body file not found: {file}"); return 1; }
                    editText = await File.ReadAllTextAsync(file);
                }
                else if (!rest[i].StartsWith("--"))
                {
                    editText = rest[i];
                }
            }
            if (string.IsNullOrWhiteSpace(editText))
            {
                Console.Error.WriteLine(editUsage);
                return 1;
            }
            var edited = await client.UpdatePullRequestCommentAsync(editPrId, editCommentId, editText);
            Console.WriteLine(JsonSerializer.Serialize(edited, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        case "pr-comment-delete" when rest.Length >= 2:
        {
            const string deleteUsage = "Usage: atl-cli bb pr-comment-delete PR_ID COMMENT_ID [--yes]   (COMMENT_ID comes from pr-comments)";
            if (!int.TryParse(rest[0], out int delPrId) || !int.TryParse(rest[1], out int delCommentId))
            {
                Console.Error.WriteLine(deleteUsage);
                return 1;
            }
            var confirmed = rest.Skip(2).Any(a => a == "--yes");

            // Same posture as jira comment-delete: a bare invocation shows who wrote the comment, when,
            // and how it opens, and changes nothing. An id alone cannot be checked by eye.
            var listed = await client.GetPullRequestCommentsAsync(delPrId);
            var match = listed.FirstOrDefault(c => c.Id == delCommentId);
            if (match is null)
            {
                Console.Error.WriteLine($"No comment {delCommentId} on pull request {delPrId}. Run: atl-cli bb pr-comments {delPrId}");
                return 1;
            }

            if (!confirmed)
            {
                var preview = match.Text.Replace("\r", " ").Replace("\n", " ").Trim();
                if (preview.Length > 120) { preview = preview[..120] + "..."; }
                Console.WriteLine($"Would delete comment {delCommentId} on pull request {delPrId}");
                Console.WriteLine($"  author:  {match.Author}");
                Console.WriteLine($"  created: {match.CreatedOn}");
                Console.WriteLine($"  starts:  {preview}");
                Console.WriteLine();
                Console.WriteLine("This cannot be undone. Re-run with --yes to delete it.");
                return 1;
            }

            Console.WriteLine(await client.DeletePullRequestCommentAsync(delPrId, delCommentId));
            return 0;
        }

        case "pr-task" when rest.Length >= 2:
        {
            if (!int.TryParse(rest[0], out int taskPrId))
            {
                Console.Error.WriteLine("Usage: atl-cli bb pr-task PR_ID \"text\" [--comment COMMENT_ID]   (COMMENT_ID comes from pr-comments)");
                return 1;
            }
            int? taskCommentId = null;
            int commentFlag = Array.IndexOf(rest, "--comment");
            if (commentFlag >= 0)
            {
                if (commentFlag + 1 >= rest.Length || !int.TryParse(rest[commentFlag + 1], out int parsedCommentId))
                {
                    Console.Error.WriteLine("--comment needs a numeric COMMENT_ID");
                    return 1;
                }
                taskCommentId = parsedCommentId;
            }
            var taskJson = await client.CreatePullRequestTaskAsync(taskPrId, rest[1], taskCommentId);
            Console.WriteLine(JsonSerializer.Serialize(taskJson, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        case "pr-task-resolve" when rest.Length >= 2:
        {
            if (!int.TryParse(rest[0], out int taskResolvePrId) || !int.TryParse(rest[1], out int resolveTaskId))
            {
                Console.Error.WriteLine("Usage: atl-cli bb pr-task-resolve PR_ID TASK_ID [--undo]   (TASK_ID comes from pr-task)");
                return 1;
            }
            bool reopenTask = rest.Skip(2).Any(a => a == "--undo");
            var taskStateJson = await client.SetPullRequestTaskStateAsync(taskResolvePrId, resolveTaskId, resolved: !reopenTask);
            Console.WriteLine(JsonSerializer.Serialize(taskStateJson, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        case "pr-resolve" when rest.Length >= 2:
        {
            if (!int.TryParse(rest[0], out int resolvePrId) || !int.TryParse(rest[1], out int resolveCommentId))
            {
                Console.Error.WriteLine("Usage: atl-cli bb pr-resolve PR_ID COMMENT_ID [--undo]   (COMMENT_ID comes from pr-comments)");
                return 1;
            }
            bool undo = rest.Skip(2).Any(a => a == "--undo");
            Console.WriteLine(await client.ResolvePullRequestCommentAsync(resolvePrId, resolveCommentId, resolved: !undo));
            return 0;
        }

        case "pr-decline" when rest.Length >= 1:
        {
            if (!int.TryParse(rest[0], out int declinePrId))
            {
                Console.Error.WriteLine("Usage: atl-cli bb pr-decline PR_ID");
                return 1;
            }
            Console.WriteLine(await client.DeclinePullRequestAsync(declinePrId));
            return 0;
        }

        case "pipeline-log" when rest.Length == 1:
            var failure = await client.GetPipelineFailureAsync(rest[0]);
            if (failure is null)
            {
                Console.WriteLine($"No failed pipeline found for {rest[0]}");
                return 0;
            }
            Console.WriteLine(JsonSerializer.Serialize(failure, new JsonSerializerOptions { WriteIndented = true }));
            return 0;

        // One pipeline's steps with state, result and duration, plus an ETA from the median of
        // recent successful runs of the same kind. Defaults to the branch's latest build.
        case "pipeline-steps" when rest.Length >= 1:
        {
            int? stepsBuild = null;
            string? stepsBranch = null;
            for (int i = 0; i < rest.Length; i++)
            {
                if (rest[i] == "--build" && i + 1 < rest.Length) { if (int.TryParse(rest[++i], out var b)) stepsBuild = b; else { Console.Error.WriteLine("--build expects a build number"); return 1; } }
                else if (rest[i].StartsWith("--build=")) { if (int.TryParse(rest[i]["--build=".Length..], out var b)) stepsBuild = b; else { Console.Error.WriteLine("--build expects a build number"); return 1; } }
                else if (!rest[i].StartsWith("--")) stepsBranch = rest[i];
            }

            if (stepsBuild is null)
            {
                if (stepsBranch is null)
                {
                    Console.Error.WriteLine("pipeline-steps needs a branch or --build N");
                    return 1;
                }
                var latest = await client.GetPipelineStatusesAsync([stepsBranch]);
                if (!latest.TryGetValue(stepsBranch, out var ls))
                {
                    Console.Error.WriteLine($"No pipeline found for {stepsBranch}");
                    return 1;
                }
                stepsBuild = ls.BuildNumber;
            }

            var report = await client.GetPipelineStepsReportAsync(stepsBuild.Value);
            if (report is null)
            {
                Console.Error.WriteLine($"Pipeline {stepsBuild} not found");
                return 1;
            }
            Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        // Poll one pipeline until it finishes or parks on a manual gate.
        // Emits one JSON line per state change (NDJSON) so callers can react as
        // it runs. Exit: 0 finished successfully, 2 finished otherwise,
        // 75 parked on a gate, 1 usage/not found.
        case "pipeline-watch" when rest.Length >= 1:
        {
            int? watchBuild = null;
            string? watchBranch = null;
            var intervalSec = 15;
            var throughGates = false;
            var watchSteps = false;

            for (int i = 0; i < rest.Length; i++)
            {
                string? Val(string flag) =>
                    rest[i] == flag && i + 1 < rest.Length ? rest[++i]
                    : rest[i].StartsWith(flag + "=") ? rest[i][(flag.Length + 1)..]
                    : null;

                if (Val("--build") is { } b)
                {
                    if (!int.TryParse(b, out var parsed))
                    {
                        Console.Error.WriteLine($"--build expects a build number, got '{b}'");
                        return 1;
                    }
                    watchBuild = parsed;
                }
                else if (Val("--interval") is { } iv)
                {
                    if (!int.TryParse(iv, out var parsed) || parsed < 1)
                    {
                        Console.Error.WriteLine($"--interval expects seconds, got '{iv}'");
                        return 1;
                    }
                    intervalSec = parsed;
                }
                else if (rest[i] == "--wait-through-gates") throughGates = true;
                else if (rest[i] == "--steps") watchSteps = true;
                else if (!rest[i].StartsWith("--")) watchBranch = rest[i];
            }

            if (watchBuild is null)
            {
                if (watchBranch is null)
                {
                    Console.Error.WriteLine("pipeline-watch needs a branch or --build N");
                    return 1;
                }
                var found = await client.GetPipelineStatusesAsync([watchBranch]);
                if (!found.TryGetValue(watchBranch, out var st))
                {
                    Console.Error.WriteLine($"No pipeline found for {watchBranch}");
                    return 1;
                }
                watchBuild = st.BuildNumber;
            }

            var jsonOpts = new JsonSerializerOptions();
            string? lastLine = null;
            var lastStepStates = new Dictionary<string, string>();

            while (true)
            {
                PipelineWatchState? snapshot;
                try
                {
                    snapshot = await client.GetPipelineStateAsync(watchBuild.Value);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
                {
                    // A dropped connection or the HttpClient's 100 s timeout throws rather than returning
                    // an error response. Watches run for tens of minutes; one blip must not end them.
                    snapshot = null;
                }

                if (snapshot is null)
                {
                    // Network blip or a transient API error: keep watching.
                    await Task.Delay(TimeSpan.FromSeconds(intervalSec));
                    continue;
                }

                // One line per change, not per poll, so a long wait stays quiet.
                var line = JsonSerializer.Serialize(snapshot, jsonOpts);
                if (line != lastLine)
                {
                    Console.WriteLine(line);
                    Console.Out.Flush();
                    lastLine = line;
                }

                // --steps: also one line per step whose state or result changed since the last poll.
                if (watchSteps)
                {
                    try
                    {
                        foreach (var step in await client.GetPipelineStepInfosAsync(watchBuild.Value))
                        {
                            var key = $"{step.State}/{step.Result}";
                            if (lastStepStates.TryGetValue(step.Name, out var prev) && prev == key) continue;
                            lastStepStates[step.Name] = key;
                            Console.WriteLine(JsonSerializer.Serialize(
                                new { Step = step.Name, step.State, step.Result, step.DurationSeconds }, jsonOpts));
                        }
                        Console.Out.Flush();
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
                    {
                        // Same as the pipeline poll: a blip skips this round rather than ending the watch.
                    }
                }

                if (snapshot.Finished)
                    return snapshot.Result == "SUCCESSFUL" ? 0 : 2;

                if (snapshot.Paused && !throughGates)
                    return 75;

                await Task.Delay(TimeSpan.FromSeconds(intervalSec));
            }
        }

        // Pipelines newest first, optionally filtered by custom selector name. JSON.
        case "pipelines":
        {
            string? selector = null;
            int limit = 25, scan = 2000;
            for (int i = 0; i < rest.Length; i++)
            {
                if (rest[i] == "--selector" && i + 1 < rest.Length) selector = rest[++i];
                else if (rest[i] == "--limit" && i + 1 < rest.Length && int.TryParse(rest[i + 1], out var l)) { limit = l; i++; }
                else if (rest[i] == "--scan" && i + 1 < rest.Length && int.TryParse(rest[i + 1], out var s)) { scan = s; i++; }
            }
            if (selector is not null && selector.StartsWith("custom:")) selector = selector["custom:".Length..];
            Console.WriteLine(JsonSerializer.Serialize(await client.ListPipelinesAsync(selector, limit, scan), new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        // One step's raw log, chosen by build number and a piece of the step name.
        case "step-log" when rest.Length >= 2 && int.TryParse(rest[0], out var logBuild):
        {
            var log = await client.GetStepLogAsync(logBuild, rest[1]);
            if (log is null)
            {
                Console.Error.WriteLine($"Build {logBuild} has no step whose name contains '{rest[1]}'");
                return 1;
            }
            Console.Write(log);
            return 0;
        }

        // Change existing, non-secured deployment variables. Several KEY=VALUE pairs in one call;
        // every key is checked before anything is written. Exit: 0 ok (changed or already set),
        // 1 usage/not found, 3 a variable is secured, 4 a write did not read back.
        case "env-var-set":
        {
            string? envName = null;
            bool dryRun = false;
            var pairs = new List<(string Key, string Value)>();
            foreach (var arg in rest)
            {
                if (arg == "--dry-run") dryRun = true;
                else if (envName is null && !arg.Contains('=')) envName = arg;
                else if (arg.IndexOf('=') is > 0 and var eq) pairs.Add((arg[..eq], arg[(eq + 1)..]));
                else { Console.Error.WriteLine($"Not a KEY=VALUE pair: '{arg}'"); return 1; }
            }
            if (envName is null || pairs.Count == 0)
            {
                Console.Error.WriteLine("Usage: atl-cli bb env-var-set ENVIRONMENT KEY=VALUE [KEY=VALUE ...] [--dry-run]");
                return 1;
            }

            // Pass 1: dry-run every pair, so a typo or secured key stops the whole call before any write.
            var plan = new List<DeploymentVariableChange>();
            foreach (var (key, value) in pairs)
                plan.Add(await client.SetDeploymentVariableAsync(envName, key, value, dryRun: true));

            var blocked = plan.FirstOrDefault(p => p.Outcome is DeploymentVariableOutcome.NoEnvironment or DeploymentVariableOutcome.NoVariable or DeploymentVariableOutcome.Secured);
            if (blocked is not null)
            {
                Console.Error.WriteLine(blocked.Outcome switch
                {
                    DeploymentVariableOutcome.NoEnvironment => $"No deployment environment named '{envName}'. Nothing was changed.",
                    DeploymentVariableOutcome.NoVariable => $"'{envName}' has no variable '{blocked.Key}' (this command never creates one). Nothing was changed.",
                    _ => $"'{blocked.Key}' is secured; this command does not change secured variables. Nothing was changed.",
                });
                return blocked.Outcome == DeploymentVariableOutcome.Secured ? 3 : 1;
            }

            var results = new List<DeploymentVariableChange>();
            if (dryRun)
                results = plan;
            else
                foreach (var (key, value) in pairs)
                    results.Add(await client.SetDeploymentVariableAsync(envName, key, value, dryRun: false));

            Console.WriteLine(JsonSerializer.Serialize(
                results.Select(r => new { r.Key, Outcome = r.Outcome.ToString(), Before = r.OldValue, After = r.NewValue }),
                new JsonSerializerOptions { WriteIndented = true }));
            return results.Any(r => r.Outcome == DeploymentVariableOutcome.ReadBackMismatch) ? 4 : 0;
        }

        // A deployment environment's variables. No name lists the environments. --key prints one
        // variable's bare value for scripts. Exit: 0 ok, 1 usage/not found, 3 the variable is secured.
        case "env-vars":
        {
            string? envName = null, onlyKey = null;
            for (int i = 0; i < rest.Length; i++)
            {
                if (rest[i] == "--key" && i + 1 < rest.Length) onlyKey = rest[++i];
                else if (rest[i].StartsWith("--key=")) onlyKey = rest[i]["--key=".Length..];
                else if (!rest[i].StartsWith("--")) envName = rest[i];
            }

            if (envName is null)
            {
                Console.WriteLine(JsonSerializer.Serialize(await client.GetDeploymentEnvironmentNamesAsync(), new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            var variables = await client.GetDeploymentVariablesAsync(envName);
            if (variables is null)
            {
                var names = await client.GetDeploymentEnvironmentNamesAsync();
                Console.Error.WriteLine($"No deployment environment named '{envName}'. Environments: {string.Join(", ", names)}");
                return 1;
            }

            if (onlyKey is null)
            {
                Console.WriteLine(JsonSerializer.Serialize(variables, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

            var match = variables.FirstOrDefault(v => v.Key == onlyKey);
            if (match is null)
            {
                Console.Error.WriteLine($"'{envName}' has no variable '{onlyKey}'");
                return 1;
            }
            if (match.Secured)
            {
                Console.Error.WriteLine($"'{onlyKey}' is a secured variable; Bitbucket does not return its value");
                return 3;
            }
            Console.WriteLine(match.Value);
            return 0;
        }

        case "pipeline-run" when rest.Length >= 1:
        {
            var runBranch = rest[0];
            string? selType = null, selPattern = null;
            var runVars = new List<(string Key, string Value)>();
            for (int i = 1; i < rest.Length; i++)
            {
                if (rest[i] == "--var" && i + 1 < rest.Length && rest[i + 1].IndexOf('=') is > 0 and var veq)
                {
                    runVars.Add((rest[i + 1][..veq], rest[i + 1][(veq + 1)..]));
                    i++;
                    continue;
                }
                string? selVal = null;
                if (rest[i] == "--selector" && i + 1 < rest.Length) selVal = rest[++i];
                else if (rest[i].StartsWith("--selector=")) selVal = rest[i].Substring("--selector=".Length);
                if (selVal is not null)
                {
                    var idx = selVal.IndexOf(':');
                    if (idx > 0) { selType = selVal.Substring(0, idx); selPattern = selVal.Substring(idx + 1); }
                    else { selType = selVal; }
                }
            }
            var triggered = await client.TriggerPipelineAsync(runBranch, selType, selPattern, runVars);
            Console.WriteLine(JsonSerializer.Serialize(triggered, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        default:
            return PrintUsage();
    }
}

async Task<int> HandleWiki(string[] args)
{
    if (args.Length == 0) return PrintUsage();

    var sub = args[0].ToLower();
    var rest = args[1..];

    switch (sub)
    {
        case "page" when rest.Length >= 1:
            {
                var pageId = ExtractPageId(rest[0]);
                bool asRaw = rest.Contains("--raw");
                var content = await client.GetConfluencePageAsync(pageId, asText: !asRaw);
                Console.WriteLine(content);
                return 0;
            }

        case "create" when rest.Length >= 3:
            {
                var parentId = ExtractPageId(rest[0]);
                var title = rest[1];
                var bodyFile = rest[2];
                bool draft = rest.Contains("--draft");

                if (!File.Exists(bodyFile))
                {
                    Console.Error.WriteLine($"Body file not found: {bodyFile}");
                    return 1;
                }
                var storageBody = await File.ReadAllTextAsync(bodyFile);
                var parent = await client.GetConfluencePageMetaAsync(parentId);
                var created = await client.CreateConfluencePageAsync(parent.SpaceId, parentId, title, storageBody, draft);
                Console.WriteLine(JsonSerializer.Serialize(created, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

        case "search" when rest.Length >= 1:
            {
                string text = rest[0];
                int limit = 25;
                for (int i = 1; i < rest.Length; i++)
                {
                    if (rest[i] == "--limit" && i + 1 < rest.Length && int.TryParse(rest[++i], out int n)) limit = n;
                }
                var hits = await client.SearchConfluenceAsync(text, limit);
                Console.WriteLine(JsonSerializer.Serialize(hits, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

        case "attachments" when rest.Length >= 1:
            {
                var pageId = ExtractPageId(rest[0]);
                var atts = await client.ListConfluenceAttachmentsAsync(pageId);
                Console.WriteLine(JsonSerializer.Serialize(atts, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

        case "download" when rest.Length >= 2:
            {
                var pageId = ExtractPageId(rest[0]);
                var pattern = rest[1];
                var outDir = rest.Length >= 3 && !rest[2].StartsWith("--") ? rest[2] : ".";
                var atts = await client.ListConfluenceAttachmentsAsync(pageId);
                int n = 0;
                foreach (var a in atts)
                {
                    if (!a.Title.Contains(pattern, StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrEmpty(a.DownloadLink)) continue;
                    var local = System.IO.Path.Combine(outDir, a.Title);
                    Console.WriteLine($"downloading: {a.Title} -> {local}");
                    await client.DownloadConfluenceAttachmentAsync(a.DownloadLink!, local);
                    n++;
                }
                Console.WriteLine($"Downloaded {n} attachment(s).");
                return 0;
            }

        case "diagram" when rest.Length >= 1:
            {
                var pageId = ExtractPageId(rest[0]);
                // Either accept a diagram name or auto-derive from the page body.
                string? diagramName = rest.Length >= 2 && !rest[1].StartsWith("--") ? rest[1] : null;
                if (diagramName is null)
                {
                    var raw = await client.GetConfluencePageAsync(pageId, asText: false);
                    var m = Regex.Match(raw, @"name=""diagramName"">([^<]+)<");
                    if (m.Success) diagramName = m.Groups[1].Value;
                }
                if (string.IsNullOrEmpty(diagramName))
                {
                    Console.Error.WriteLine("Could not derive diagram name from the page; pass it as the second argument.");
                    return 1;
                }
                var xml = await client.GetDrawioDiagramAsync(pageId, diagramName);
                Console.Write(xml);
                return 0;
            }

        case "update" when rest.Length >= 3:
            {
                var pageId = ExtractPageId(rest[0]);
                var title = rest[1];
                var bodyFile = rest[2];
                bool draft = rest.Contains("--draft");

                if (!File.Exists(bodyFile))
                {
                    Console.Error.WriteLine($"Body file not found: {bodyFile}");
                    return 1;
                }
                var storageBody = await File.ReadAllTextAsync(bodyFile);
                var updated = await client.UpdateConfluencePageAsync(pageId, title, storageBody, draft);
                Console.WriteLine(JsonSerializer.Serialize(updated, new JsonSerializerOptions { WriteIndented = true }));
                return 0;
            }

        default:
            return PrintUsage();
    }
}

static string ExtractPageId(string idOrUrl)
{
    if (idOrUrl.Contains("/pages/"))
    {
        var match = Regex.Match(idOrUrl, @"/pages/(?:edit-v2/)?(\d+)");
        if (match.Success) return match.Groups[1].Value;
    }
    return idOrUrl;
}

int PrintUsage()
{
    Console.Error.WriteLine("""
    Usage: atl-cli <service> <command> [args...]

    Jira:
      atl-cli jira status PROJ-101 [PROJ-102 ...]    Batch ticket statuses (JSON)
      atl-cli jira issue PROJ-101                    Full issue details (incl. fields.storyPoints)
      atl-cli jira issue PROJ-101 --text             Description + comments rendered as markdown
      atl-cli jira search "<jql>" [--limit N] [--fields a,b]
                                                     Search issues by JQL (JSON results)
      atl-cli jira sprint PROJ-101 --current         Move an issue into the active sprint
      atl-cli jira sprint PROJ-101 --id 123          Move an issue into a specific sprint
      atl-cli jira sprint --list PROJ                List active/future sprints with start/end dates and goal (JSON)
      atl-cli jira transition PROJ-101 "In Progress" Transition ticket status
      atl-cli jira create --project KEY --type Task --summary "..." [--assignee @me]
                                                     Create an issue (prints JSON incl. key)
      atl-cli jira comment PROJ-101 "text"           Add a comment (plain text -> ADF)
      atl-cli jira comment PROJ-101 --body-file FILE Add a comment from a plain-text file
      atl-cli jira comment PROJ-101 --adf-file FILE  Add a comment from a raw ADF JSON doc (rich formatting)
      atl-cli jira comment PROJ-101 --md-file FILE   Add a comment from markdown (converted to ADF)
      atl-cli jira comments PROJ-101                 List an issue's comments (JSON, incl. ids)
      atl-cli jira comment-edit PROJ-101 ID "text" | --body-file FILE | --md-file FILE | --adf-file FILE
                                                     Replace a comment's body in place (keeps its id and date)
      atl-cli jira priority PROJ-101 High            Set the priority (exact name or unambiguous prefix;
                                                     --list shows the instance's names)
      atl-cli jira delete PROJ-101 [--yes]           Delete an issue. Without --yes, prints what would
                                                     go and changes nothing. Irreversible.
      atl-cli jira comment-delete PROJ-101 ID [--yes]
                                                     Delete one comment. Without --yes, prints what
                                                     would go and changes nothing. Irreversible.
      atl-cli jira attach PROJ-101 shot.png [more...] Attach one or more files (images render inline)
      atl-cli jira attachments PROJ-101              List an issue's attachments (JSON: id, filename, type, size)
      atl-cli jira download PROJ-101 <pattern|id|--all> [dir]
                                                     Save attachments locally; prints each saved path
      atl-cli jira describe PROJ-101 "text"          Set the description (plain text -> ADF; replaces existing)
      atl-cli jira describe PROJ-101 --body-file FILE Set the description from a plain-text file
      atl-cli jira describe PROJ-101 --adf-file FILE Set the description from a raw ADF JSON doc (rich formatting)
      atl-cli jira describe PROJ-101 --md-file FILE  Set the description from markdown (converted to ADF)
      atl-cli jira summary PROJ-101 "new title"      Set the summary/title (replaces existing)
      atl-cli jira type PROJ-101 Task                Change the issue type (Story <-> Task etc.; same workflow only)
      atl-cli jira assign PROJ-101 @me|ACCOUNT_ID|--none
                                                     Set or clear the assignee
      atl-cli jira summary PROJ-101 --body-file FILE Set the summary from a file (first line wins; trimmed)
      atl-cli jira label PROJ-101 [PROJ-102 ...] --add LABEL [--remove LABEL]
                                                     Add/remove labels, leaving the issue's other labels alone
      atl-cli jira history PROJ-101                Every status change, oldest first (JSON: At, By, From, To)
      atl-cli jira history PROJ-101 --all [--field Sprint]
                                                   Every field change, oldest first (JSON: At, By, Field, From, To)
      atl-cli jira links PROJ-101                  An issue's links with their ids (JSON)
      atl-cli jira unlink LINK_ID                  Remove one link, by id from `jira links`
      atl-cli jira link PROJ-101 PROJ-102 [--type Relates]
      atl-cli jira points PROJ-101 5                 Set Story Points (field auto-detected)
                                                     Link two issues ("relates to" by default)

    Bitbucket:
      atl-cli bb pipeline PROJ-101 [PROJ-102 ...]    Pipeline status per branch (JSON)
      atl-cli bb pipeline-log PROJ-101                Failed step + error details
      atl-cli bb pipeline-watch BRANCH [--build N] [--interval S] [--wait-through-gates] [--steps]
      atl-cli bb pipeline-steps BRANCH [--build N]  Steps with state/result/duration + ETA (JSON)
                                                     Poll until the pipeline ends or parks on a manual gate.
                                                     Streams one JSON line per state change.
                                                     Exit 0 ok, 2 failed, 75 waiting on a gate.
      atl-cli bb pipeline-run BRANCH [--selector custom:PATTERN] [--var KEY=VALUE ...]
                                                     Trigger a pipeline (default branch pipeline, or a custom: one),
                                                     optionally with run-time variables
      atl-cli bb pipelines [--selector custom:NAME] [--limit N] [--scan N]
                                                     Pipelines newest first (build, created, creator, ref, selector, result);
                                                     --selector keeps custom pipelines whose name contains NAME
      atl-cli bb step-log BUILD STEP-NAME-PART       Print one step's raw log (first step whose name contains the text)
      atl-cli bb env-vars [ENVIRONMENT] [--key KEY]  Deployment environment variables (JSON; secured values never shown).
                                                     No ENVIRONMENT lists the environments; --key prints one bare value.
      atl-cli bb env-var-set ENVIRONMENT KEY=VALUE [KEY=VALUE ...] [--dry-run]
                                                     Change existing non-secured deployment variables; prints before/after
      atl-cli bb pr PROJ-101 [--state OPEN|MERGED|...] PRs for a source branch (JSON)
      atl-cli bb prs [--state OPEN|MERGED|...] [--limit N]  Every PR in the repo (default OPEN, 50), newest update first (JSON)
      atl-cli bb pr-get PR_ID                         One PR as JSON: author, state, draft, head commit, approvals,
                                                     and Build (PENDING|INPROGRESS|SUCCESSFUL|FAILED) for that commit;
                                                     MergeQueue: newest develop merge-queue run (build, Status
                                                     PENDING|IN_PROGRESS|SUCCESSFUL|FAILED|STOPPED, QueuedBy), null if never queued
      atl-cli bb pr-body PR_ID                        Print a PR's current description (for get-then-edit round-tripping)
      atl-cli bb upload FILE [FILE ...]               Upload to repo Downloads; prints the URL and markdown (for PR images)
      atl-cli bb pr-create --source BRANCH --title "..." [--dest develop] [--description... | --description-file FILE] [--draft]
                                                     Create a pull request (prints JSON incl. id)
      atl-cli bb pr-edit PR_ID [--title "..."] [--description... | --description-file FILE] [--draft true|false] [--dest BRANCH]
                                                     Update a PR's title/description/draft state
      atl-cli bb pr-comments PR_ID                    List a PR's comments (general + inline) as JSON
      atl-cli bb pr-comment PR_ID "text"             Add a PR comment (markdown)
      atl-cli bb pr-comment PR_ID --body-file FILE   Add a PR comment from a file
                                                     Add [--parent COMMENT_ID] to reply in an existing thread
                                                     Add --file PATH [--line N] for an inline comment (N = line in the
                                                     new version; --old anchors N to the old version, for removed lines)
      atl-cli bb pr-comment-edit PR_ID COMMENT_ID "text" | --body-file FILE
                                                 Replace a PR comment's body (author only)
      atl-cli bb pr-comment-delete PR_ID COMMENT_ID [--yes]
                                                 Delete a PR comment (author only). Without --yes, shows
                                                 who wrote it, when, and how it opens
      atl-cli bb pr-resolve PR_ID COMMENT_ID        Mark a comment thread resolved ([--undo] reopens it)
      atl-cli bb pr-task PR_ID "text" [--comment COMMENT_ID]
                                                 Create a PR task, attached to a comment when --comment is given
      atl-cli bb pr-task-resolve PR_ID TASK_ID [--undo]
                                                 Mark a PR task resolved ([--undo] reopens it)
      atl-cli bb pr-decline PR_ID                    Decline (close without merging) a pull request

    Confluence:
      atl-cli wiki page <id-or-url>                  Get page content (text)
      atl-cli wiki page <id-or-url> --raw            Get page content (raw HTML)
      atl-cli wiki create <parent-id> <title> <body.xhtml> [--draft]
                                                     Create child page (storage XHTML body)
      atl-cli wiki update <page-id> <title> <body.xhtml> [--draft]
                                                     Update existing page
      atl-cli wiki diagram <page-id> [diagram-name]  Fetch the draw.io diagram XML
      atl-cli wiki search "text" [--limit N]         Search Confluence pages (JSON results)

    Options:
      --as-curl                                      Print the curl command instead of executing
    """);
    return 1;
}

// Per-command detail. Keyed "<service> <command>"; only verbs whose FLAGS are worth spelling out
// need an entry -- everything else falls back to the full usage, which already carries a one-line
// summary per verb. Placeholders stay PROJ-101 style: this repo is public.
static Dictionary<string, string> HelpTopics() => new(StringComparer.OrdinalIgnoreCase)
{
    ["jira comment"] = """
    atl-cli jira comment KEY <body>            Add a comment to an issue.

      KEY "text"                Plain text, converted to ADF.
      KEY --body-file FILE      Plain text from a file, converted to ADF.
      KEY --md-file FILE        Markdown from a file, converted to ADF.
                                Headings, lists, code blocks and inline `code` survive.
      KEY --adf-file FILE       Raw ADF JSON document, posted as-is. Full control.

    To change an existing comment, use: atl-cli jira comment-edit KEY ID ...
    """,

    ["jira comment-edit"] = """
    atl-cli jira comment-edit KEY ID <body>    REPLACE one comment's body. (ID comes from jira comments.)

      KEY ID "text"             Plain text, converted to ADF.
      KEY ID --body-file FILE   Plain text from a file, converted to ADF.
      KEY ID --md-file FILE     Markdown from a file, converted to ADF.
      KEY ID --adf-file FILE    Raw ADF JSON document, sent as-is. Full control.

    The comment keeps its id, author and created date; Jira marks it as edited.

    To change part of a comment, round-trip its ADF:
      1. atl-cli jira comments PROJ-101 | jq '.comments[] | select(.id=="ID").body' > body.json
      2. edit body.json
      3. atl-cli jira comment-edit PROJ-101 ID --adf-file body.json

    Jira permissions separate editing your OWN comments from editing anyone's. A 403 usually
    means the token holds only the former and the comment belongs to someone else.
    """,

    ["jira delete"] = """
    atl-cli jira delete KEY [--yes]   Delete an issue.

      KEY                       Dry run. Prints the summary, status and assignee, exits non-zero,
                                deletes nothing.
      KEY --yes                 Actually delete it.

    Irreversible -- Jira keeps no trash, so a deleted issue is gone for everyone, with its comments,
    attachments and links. Transitioning it to a closed status is the reversible alternative.
    An issue with subtasks is refused; delete or move the subtasks first.
    A 403 means the token's user lacks the project's Delete Issues permission.
    """,

    ["jira comment-delete"] = """
    atl-cli jira comment-delete KEY ID [--yes]  Delete one comment. (ID comes from jira comments.)

      KEY ID                    Dry run. Prints the comment's author, date and opening line,
                                exits non-zero, deletes nothing.
      KEY ID --yes              Actually delete it.

    Irreversible -- Jira keeps no trash for comments, so a deleted comment is gone for everyone.
    Save the body first if it is worth keeping: atl-cli jira comments KEY.

    Jira permissions separate deleting your OWN comments from deleting anyone's. A 403 usually
    means the token holds only the former and the comment belongs to someone else.
    """,

    ["jira describe"] = """
    atl-cli jira describe KEY <body>           REPLACE an issue's description.

      KEY "text"                Plain text, converted to ADF.
      KEY --body-file FILE      Plain text from a file, converted to ADF.
      KEY --md-file FILE        Markdown from a file, converted to ADF.
      KEY --adf-file FILE       Raw ADF JSON document, sent as-is. Full control.

    This REPLACES the whole description -- there is no append. To add to a rich description
    without flattening its formatting, edit it in place:

      1. atl-cli jira issue PROJ-101            -> read .fields.description (an ADF document)
      2. splice your new nodes into its .content array
      3. atl-cli jira describe PROJ-101 --adf-file edited.json

    That preserves existing headings, code blocks, tables and inline marks exactly. Converting a
    rich description to text and back does not.
    """,

    ["jira create"] = """
    atl-cli jira create --project KEY --type Task --summary "..." [--assignee @me]

    Prints the created issue as JSON, including its key.

    There is NO --description flag; one is silently ignored. Set the description afterwards:
      atl-cli jira describe PROJ-101 --md-file body.md
    """,

    ["jira search"] = """
    atl-cli jira search "<jql>" [--limit N] [--fields a,b]

    Returns a FLATTENED JSON array -- Key, Summary, Status, IssueType, Assignee (display name) --
    not Jira's {issues:[...]} envelope, and no accountId. To get an accountId (for an ADF mention
    node, say), run `atl-cli jira issue PROJ-101` on an issue that person is assigned to and read
    .fields.assignee.accountId.

    --limit defaults to 25 and may exceed Jira's 100-per-page cap; further pages are fetched
    until the limit is met.
    """,

    ["bb env-vars"] = """
    atl-cli bb env-vars [ENVIRONMENT] [--key KEY]

      (no args)                 List the repository's deployment environment names (JSON).
      ENVIRONMENT               That environment's variables as JSON: Key, Value, Secured.
                                The name is matched case-insensitively ("Production", "production").
      ENVIRONMENT --key KEY     Print just that variable's value, for scripts:
                                  action=$(atl-cli bb env-vars Production --key DbDeployAction)

    Secured variables are listed with Value null: Bitbucket never returns their values, so this
    cannot leak a secret. With --key, a secured variable exits 3; an unknown environment or key exits 1.

    Needs read access to pipelines/deployments on the Bitbucket token.
    """,

    ["bb env-var-set"] = """
    atl-cli bb env-var-set ENVIRONMENT KEY=VALUE [KEY=VALUE ...] [--dry-run]

    Changes the value of deployment variables that already exist and are not secured, e.g.
      atl-cli bb env-var-set Staging DeployMode=safe LegacyMode=safe --dry-run

    Every key is checked before anything is written: an unknown environment or key, or a secured
    variable, stops the whole call with nothing changed. It never creates or deletes a variable.
    Each write is read back. Prints JSON per key: Key, Outcome (Changed, Unchanged, DryRun,
    ReadBackMismatch), Before, After.

    Exit: 0 ok, 1 usage/not found, 3 a secured variable was named, 4 a write did not read back.
    Needs repository admin (write access to pipeline variables) on the Bitbucket token; without it
    the PUT fails with 403.
    """,

    ["wiki update"] = """
    atl-cli wiki update <page-id> <title> <body.xhtml> [--draft]

    The body is Confluence STORAGE XHTML and must start with an XHTML element; a body that does
    not is rejected. Prefer a surgical edit -- `wiki page <id> --raw` to fetch, change only the
    passage you mean, push it back -- so inline-comment anchors survive.

    Note `--raw` PREPENDS a "# {title}" display line that is NOT part of the body. Strip
    everything before the first '<' before sending it back.

    On success the real stored version is echoed, and a version that did not advance is an error,
    so an identical-content no-op cannot look like a successful write.
    """,
};

// Resolves the most specific topic the caller asked for: "<service> <command>", then the full
// usage. Always stdout, always 0.
int PrintHelp(string[] rest)
{
    if (rest.Length >= 2 && HelpTopics().TryGetValue($"{rest[0]} {rest[1]}", out var topic))
    {
        Console.WriteLine(topic.TrimEnd());
        return 0;
    }

    var usage = new StringWriter();
    var previous = Console.Error;
    Console.SetError(usage);
    PrintUsage();
    Console.SetError(previous);
    Console.WriteLine(usage.ToString().TrimEnd());

    if (rest.Length >= 2)
    {
        Console.WriteLine();
        Console.WriteLine($"(no detailed help for \"{rest[0]} {rest[1]}\"; its one-line form is listed above)");
    }

    return 0;
}
