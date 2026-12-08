using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Intellifer.Hub.Application;

/// <summary>Where the files of decrypted email are uploaded: ENCRYPTED_MAIL_API_URL, with an optional key header.</summary>
public sealed class EncryptedMailOptions
{
    public const string Section = "EncryptedMail";

    /// <summary>The upload endpoint, query string included, e.g. http://192.168.1.13:8090/api/verify-false-negatives?format=json.</summary>
    public string? ApiUrl { get; set; }

    public string? ApiKey { get; set; }

    public string ApiKeyHeader { get; set; } = "X-Api-Key";

    /// <summary>How long to wait for the API's answer; verifying the files can take over 10 minutes.</summary>
    public int TimeoutMinutes { get; set; } = 20;

    /// <summary>
    /// Which file goes in which form field: "field=word,field=word". A file goes in a field when its name contains the
    /// word (case ignored). All of an email's files are sent in one request.
    /// </summary>
    public string FileFields { get; set; } = "bom_file=bom,verification_result_file=verification,tc_extracted_file=tc_extracted";

    /// <summary>The file whose text becomes the intake's description (with the API's response): a word in its name.</summary>
    public string BodyFile { get; set; } = "verification";

    /// <summary>Files attached to the intake: words in their names, comma-separated.</summary>
    public string AttachFiles { get; set; } = "mtc.pdf";

    /// <summary>The Plane project that gets an intake once the API accepts an encrypted email's files.</summary>
    public string PlaneProject { get; set; } = "IDP Crane";

    public bool IsConfigured => Uri.TryCreate(ApiUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
}

/// <summary>A stored file of a decrypted email. No content: it was already sent.</summary>
public sealed record EncryptedFile(Guid Id, string FileName, string ContentType, byte[]? Content);

/// <summary>A decrypted email whose files wait to be uploaded together.</summary>
public sealed record EncryptedUploadJob(string GmailMessageId, IReadOnlyList<EncryptedFile> Files, int Attempts);

/// <summary>A file and the form field it is sent in.</summary>
public sealed record UploadPart(string Field, EncryptedFile File);

/// <summary>What the API answered.</summary>
public sealed record ApiAnswer(int Status, string Body)
{
    public bool IsSuccess => Status is >= 200 and < 300;

    /// <summary>Worth trying again later: the API is down or busy, not refusing the files.</summary>
    public bool IsTemporary => Status is >= 500 or 408 or 429;
}

/// <summary>What became of an email's upload: Pending, Sent or Failed, with the API's answer.</summary>
public sealed record EncryptedUploadResult(string State, int? Status, string? Response, string? Error)
{
    public bool IsSent => State == "Sent";

    public bool IsFailed => State == "Failed";
}

/// <summary>The Postgres queue of files from decrypted email: one row per file, sent per email.</summary>
public interface IEncryptedMailOutbox
{
    /// <summary>Queues every file of the email; an email already queued is left as it is.</summary>
    Task QueueAsync(string gmailMessageId, IReadOnlyList<MailFile> files, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>The upload of this email's files, or null when it had none.</summary>
    Task<EncryptedUploadResult?> GetResultAsync(string gmailMessageId, CancellationToken cancellationToken);

    /// <summary>Emails with files waiting, each with all of its waiting files.</summary>
    Task<IReadOnlyList<EncryptedUploadJob>> GetDueAsync(int take, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Keeps the API's answer on every file of the email and drops the stored files.</summary>
    Task MarkSentAsync(string gmailMessageId, ApiAnswer answer, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>A failed try: retried at <paramref name="retryAt"/>, or given up when it is null.</summary>
    Task MarkFailedAsync(string gmailMessageId, string error, ApiAnswer? answer, DateTimeOffset? retryAt, CancellationToken cancellationToken);
}

/// <summary>Uploads an email's files in one request. Returns whatever the API answered; throws only when it did not answer.</summary>
public interface IEncryptedMailApi
{
    Task<ApiAnswer> UploadAsync(string gmailMessageId, IReadOnlyList<UploadPart> parts, CancellationToken cancellationToken);
}

/// <summary>Puts each file in its form field, by name (ENCRYPTED_MAIL_API_FILES).</summary>
public static class UploadFields
{
    public static (IReadOnlyList<UploadPart> Parts, string? Error) Match(string? spec, IReadOnlyList<EncryptedFile> files)
    {
        var rules = (spec ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(rule => rule.Split('=', 2, StringSplitOptions.TrimEntries))
            .Where(rule => rule.Length == 2 && rule[0].Length > 0 && rule[1].Length > 0)
            .ToList();
        if (rules.Count == 0)
            return ([], "ENCRYPTED_MAIL_API_FILES is empty: set field=word pairs, e.g. bom_file=bom.");

        var names = string.Join(", ", files.Select(file => file.FileName));
        var parts = new List<UploadPart>();
        foreach (var rule in rules)
        {
            var matches = files.Where(file => file.FileName.Contains(rule[1], StringComparison.OrdinalIgnoreCase)).ToList();
            if (matches.Count != 1)
                return ([], matches.Count == 0
                    ? $"No file for {rule[0]}: no file name contains \"{rule[1]}\" (files: {names})."
                    : $"Several files for {rule[0]} contain \"{rule[1]}\": {string.Join(", ", matches.Select(file => file.FileName))}.");
            parts.Add(new UploadPart(rule[0], matches[0]));
        }

        var twice = parts.GroupBy(part => part.File.Id).FirstOrDefault(group => group.Count() > 1);
        return twice is null
            ? (parts, null)
            : ([], $"{twice.First().File.FileName} matches several fields ({string.Join(", ", twice.Select(part => part.Field))}).");
    }
}

/// <summary>Which decrypted files feed the intake: its description text and its attachments, picked by a word in the name.</summary>
public static class IntakeFiles
{
    /// <summary>The files for ENCRYPTED_MAIL_ATTACH_FILES; a word that fits no file, or several, attaches nothing.</summary>
    public static IReadOnlyList<MailFile> Attachments(EncryptedMailOptions options, IReadOnlyList<MailFile> files) =>
        (options.AttachFiles ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(word => One(word, files))
            .OfType<MailFile>()
            .Distinct()
            .ToList();

    /// <summary>The text of the ENCRYPTED_MAIL_BODY_FILE file, or null when no single file fits or it is not text.</summary>
    public static string? Body(EncryptedMailOptions options, IReadOnlyList<MailFile> files)
    {
        if (string.IsNullOrWhiteSpace(options.BodyFile) || One(options.BodyFile.Trim(), files) is not { } file)
            return null;
        try
        {
            var text = new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetString(file.Data).TrimStart('\uFEFF');
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (System.Text.DecoderFallbackException)
        {
            return null;
        }
    }

    private static MailFile? One(string word, IReadOnlyList<MailFile> files)
    {
        var matches = files.Where(file => file.FileName.Contains(word, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }
}

/// <summary>Uploads each decrypted email's files to the API in one request and keeps its response.</summary>
public sealed class EncryptedMailForwarder(
    IEncryptedMailOutbox outbox,
    IEncryptedMailApi api,
    IOptions<EncryptedMailOptions> options,
    TimeProvider clock,
    ILogger<EncryptedMailForwarder> logger)
{
    public const int MaxAttempts = 10;
    public const int MaxResponseLength = 100_000;

    public async Task<int> RunOnceAsync(CancellationToken cancellationToken)
    {
        // Without an address the files simply wait in the queue.
        if (!options.Value.IsConfigured)
            return 0;

        var sent = 0;
        foreach (var job in await outbox.GetDueAsync(5, clock.GetUtcNow(), cancellationToken))
        {
            if (job.Files.Any(file => file.Content is null))
            {
                await outbox.MarkFailedAsync(job.GmailMessageId, "A file is no longer stored.", null, null, cancellationToken);
                continue;
            }

            // Files that do not fit the fields will not fit on a retry either: kept as failed, with the reason.
            var (parts, mismatch) = UploadFields.Match(options.Value.FileFields, job.Files);
            if (mismatch is not null)
            {
                await outbox.MarkFailedAsync(job.GmailMessageId, mismatch, null, null, cancellationToken);
                logger.LogWarning("Email {Email} was not uploaded: {Error}", job.GmailMessageId, mismatch);
                continue;
            }

            ApiAnswer? answer = null;
            string error;
            try
            {
                answer = await api.UploadAsync(job.GmailMessageId, parts, cancellationToken);
                answer = answer with { Body = TextClip.Clip(answer.Body, MaxResponseLength) };
                if (answer.IsSuccess)
                {
                    await outbox.MarkSentAsync(job.GmailMessageId, answer, clock.GetUtcNow(), cancellationToken);
                    sent++;
                    logger.LogInformation("Uploaded {Count} file(s) of email {Email} ({Status})", parts.Count, job.GmailMessageId, answer.Status);
                    continue;
                }

                error = $"The API answered {answer.Status}.";
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                error = TextClip.Clip(exception.Message, 1_000);
            }

            // A refusal (4xx) will not change on a retry; an outage or a busy API might.
            var attempts = job.Attempts + 1;
            DateTimeOffset? retryAt = answer is { IsTemporary: false } || attempts >= MaxAttempts
                ? null
                : clock.GetUtcNow() + TimeSpan.FromSeconds(Math.Min(60 * Math.Pow(2, attempts - 1), 7_200));
            await outbox.MarkFailedAsync(job.GmailMessageId, error, answer, retryAt, cancellationToken);
            logger.LogWarning(
                "Uploading the files of email {Email} failed (attempt {Attempts}){Final}: {Error}",
                job.GmailMessageId, attempts, retryAt is null ? ", giving up" : "", error);
        }

        return sent;
    }
}
