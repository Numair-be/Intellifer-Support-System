using System.Text.Json;
using Intellifer.Hub.Application;
using Intellifer.Hub.Infrastructure;
using Intellifer.Hub.Infrastructure.Gmail;
using Microsoft.Extensions.Options;

namespace Intellifer.Hub.Worker;

/// <summary>
/// A manual check run inside the worker container. Changes nothing in the hub (no database, no tickets, no labels),
/// except with --process.
///
///   dotnet Intellifer.Hub.Worker.dll --check-encrypted [--query "gmail search"] [--no-upload]
///       finds encrypted emails in the mailbox, decrypts them and uploads their files to ENCRYPTED_MAIL_API_URL,
///       showing each step and the API's answer
///   dotnet Intellifer.Hub.Worker.dll --check-encrypted --query "..." --process
///       hands the emails found to the hub as if they had just arrived: the real flow (API upload, IDP Crane intake,
///       team notification), for mail that arrived before the hub could read it
///   dotnet Intellifer.Hub.Worker.dll --check-encrypted --query "..." --no-upload --save
///       also writes the decrypted files to /tmp/decrypted/<email id>/ inside the container
///   dotnet Intellifer.Hub.Worker.dll --check-encrypted --show-api
///       lists the API's upload endpoints from its OpenAPI description
/// </summary>
public static class EncryptedMailCheck
{
    public const string Flag = "--check-encrypted";
    private const string DefaultQuery = "filename:p7m newer_than:30d";

    public static async Task<int> RunAsync(IServiceProvider services, string[] args)
    {
        var options = services.GetRequiredService<IOptions<EncryptedMailOptions>>().Value;
        // Room for every upload of the run to wait its full time.
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(10 + 5 * Math.Clamp(options.TimeoutMinutes, 1, 120)));
        if (args.Contains("--show-api"))
            return await ShowApiAsync(services, options, stop.Token);

        var gmail = services.GetRequiredService<GmailMailboxClient>();
        if (!gmail.IsConfigured)
        {
            Console.WriteLine("Gmail is not configured (GMAIL_CLIENT_ID, GMAIL_CLIENT_SECRET, GMAIL_REFRESH_TOKEN).");
            return 1;
        }

        var query = Value(args, "--query") ?? DefaultQuery;
        var process = args.Contains("--process");
        // With --process the hub's own worker uploads the files; uploading here too would send them twice.
        var upload = !args.Contains("--no-upload") && !process;
        var ready = new List<string>();
        var ids = await gmail.SearchMessageIdsAsync(query, 5, stop.Token);
        Console.WriteLine($"Gmail search \"{query}\": {ids.Count} email(s), newest first (at most 5).");
        if (upload && !options.IsConfigured)
            Console.WriteLine("ENCRYPTED_MAIL_API_URL is not set, so files are not uploaded.");

        foreach (var id in ids)
        {
            var mail = await gmail.GetMessageAsync(id, stop.Token);
            if (mail is null)
                continue;

            Console.WriteLine();
            Console.WriteLine($"== {mail.ReceivedAt:yyyy-MM-dd HH:mm} UTC  from {mail.FromHeader}  \"{mail.Subject}\"  (id {mail.Id})");
            if (!mail.Encrypted)
            {
                Console.WriteLine("   not encrypted");
                continue;
            }

            if (mail.DecryptionError is { } error)
            {
                Console.WriteLine($"   DECRYPTION FAILED: {error}");
                continue;
            }

            var content = mail.Decrypted!;
            ready.Add(mail.Id);
            Console.WriteLine("   decrypted OK");
            Console.WriteLine($"   text: {Preview(content.Text ?? content.Html)}");
            if (args.Contains("--save"))
                Console.WriteLine($"   saved to {Save(mail.Id, content)}");
            Console.WriteLine($"   files: {(content.Files.Count == 0 ? "none" : string.Join(", ", content.Files.Select(file => $"{file.FileName} ({file.ContentType}, {file.Data.Length:N0} bytes)")))}");
            if (!upload || !options.IsConfigured)
                continue;

            var stored = content.Files.Select(file => new EncryptedFile(Guid.NewGuid(), file.FileName, file.ContentType, file.Data)).ToList();
            var (parts, mismatch) = UploadFields.Match(options.FileFields, stored);
            if (mismatch is not null)
            {
                Console.WriteLine($"   NOT UPLOADED: {mismatch}");
                Console.WriteLine("   Set ENCRYPTED_MAIL_API_FILES (field=word in the file name, comma-separated) to match these files.");
                continue;
            }

            Console.WriteLine($"   fields: {string.Join(", ", parts.Select(part => $"{part.Field} = {part.File.FileName}"))}");
            try
            {
                var answer = await services.GetRequiredService<IEncryptedMailApi>().UploadAsync(mail.Id, parts, stop.Token);
                Console.WriteLine($"   upload -> {options.ApiUrl}: {answer.Status} {(answer.IsSuccess ? "OK" : "NOT ACCEPTED")}");
                Console.WriteLine($"   response: {TextClip.Clip(answer.Body, 5_000)}");
            }
            catch (Exception exception)
            {
                Console.WriteLine($"   upload -> {options.ApiUrl}: NO ANSWER ({exception.Message})");
            }
        }

        if (process)
        {
            Console.WriteLine();
            if (ready.Count == 0)
            {
                Console.WriteLine("Nothing to process: no email above was decrypted.");
                return 1;
            }

            await using var scope = services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<GmailInboundSync>().ProcessAsync(ready, stop.Token);
            Console.WriteLine($"Handed {ready.Count} email(s) to the hub. The worker now uploads the files and, once the API accepts them,");
            Console.WriteLine("creates the intake and tells the team. Follow it with GET /api/emails/encrypted.");
        }

        return 0;
    }

    /// <summary>Reads the API's /openapi.json (FastAPI and most frameworks publish one next to /docs).</summary>
    private static async Task<int> ShowApiAsync(IServiceProvider services, EncryptedMailOptions options, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(options.ApiUrl, UriKind.Absolute, out var configured))
        {
            Console.WriteLine("Set ENCRYPTED_MAIL_API_URL first, e.g. http://192.168.29.33:8090/docs.");
            return 1;
        }

        var address = new Uri(configured, "/openapi.json");
        using var document = JsonDocument.Parse(
            await services.GetRequiredService<IHttpClientFactory>().CreateClient(EncryptedMailApiClient.HttpClientName)
                .GetStringAsync(address, cancellationToken));
        var root = document.RootElement;
        Console.WriteLine($"Endpoints of {configured.GetLeftPart(UriPartial.Authority)} (from {address}):");
        foreach (var path in root.GetProperty("paths").EnumerateObject())
        {
            foreach (var operation in path.Value.EnumerateObject())
            {
                var line = $"  {operation.Name.ToUpperInvariant(),-6} {path.Name}";
                if (operation.Value.TryGetProperty("requestBody", out var body)
                    && body.TryGetProperty("content", out var types))
                {
                    foreach (var type in types.EnumerateObject())
                    {
                        line += $"   [{type.Name}]";
                        if (type.Name == "multipart/form-data")
                            line += " fields: " + string.Join(", ", Fields(root, type.Value));
                    }
                }

                Console.WriteLine(line);
            }
        }

        Console.WriteLine();
        Console.WriteLine("Set ENCRYPTED_MAIL_API_URL to the upload endpoint (base address + path) and ENCRYPTED_MAIL_API_FILE_FIELD to its file field.");
        return 0;
    }

    private static IEnumerable<string> Fields(JsonElement root, JsonElement mediaType)
    {
        if (!mediaType.TryGetProperty("schema", out var schema))
            return [];
        if (schema.TryGetProperty("$ref", out var reference))
        {
            // "#/components/schemas/Body_upload_upload_post"
            var target = root;
            foreach (var part in reference.GetString()!.TrimStart('#', '/').Split('/'))
                target = target.GetProperty(part);
            schema = target;
        }

        var required = schema.TryGetProperty("required", out var list)
            ? list.EnumerateArray().Select(item => item.GetString()).ToHashSet()
            : [];
        return schema.TryGetProperty("properties", out var properties)
            ? properties.EnumerateObject().Select(property =>
                $"{property.Name}{(property.Value.TryGetProperty("format", out var format) && format.GetString() == "binary" ? " (file)" : "")}{(required.Contains(property.Name) ? " *required" : "")}")
            : [];
    }

    /// <summary>Writes the decrypted text and files to /tmp/decrypted/&lt;email id&gt;/; returns the folder.</summary>
    private static string Save(string emailId, DecryptedContent content)
    {
        var folder = Path.Combine(Path.GetTempPath(), "decrypted", string.Concat(emailId.Where(char.IsLetterOrDigit)));
        Directory.CreateDirectory(folder);
        if (!string.IsNullOrWhiteSpace(content.Text))
            File.WriteAllText(Path.Combine(folder, "_email-text.txt"), content.Text);
        if (!string.IsNullOrWhiteSpace(content.Html))
            File.WriteAllText(Path.Combine(folder, "_email-text.html"), content.Html);
        foreach (var file in content.Files)
        {
            // The name came from the email: keep only its last part, so it cannot point outside the folder.
            var name = Path.GetFileName(file.FileName.Replace('\\', '/'));
            File.WriteAllBytes(Path.Combine(folder, string.IsNullOrWhiteSpace(name) || name is "." or ".." ? "file" : name), file.Data);
        }

        return folder;
    }

    private static string? Value(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static string Preview(string? text) =>
        string.IsNullOrWhiteSpace(text) ? "(none)" : TextClip.Clip(text.ReplaceLineEndings(" ").Trim(), 300);
}
