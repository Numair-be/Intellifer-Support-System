using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Intellifer.Hub.Application;

/// <summary>Where the files of decrypted email are uploaded: ENCRYPTED_MAIL_API_URL, with an optional key header.</summary>
public sealed class EncryptedMailOptions
{
    public const string Section = "EncryptedMail";

    public string? ApiUrl { get; set; }

    public string? ApiKey { get; set; }

    public string ApiKeyHeader { get; set; } = "X-Api-Key";

    /// <summary>The multipart form field the file is sent in.</summary>
    public string FileField { get; set; } = "file";

    public bool IsConfigured => Uri.TryCreate(ApiUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https";
}

/// <summary>One file of a decrypted email, waiting to be uploaded. No content: it was already sent.</summary>
public sealed record EncryptedFileJob(Guid Id, string GmailMessageId, string FileName, string ContentType, byte[]? Content, int Attempts);

/// <summary>What the API answered.</summary>
public sealed record ApiAnswer(int Status, string Body)
{
    public bool IsSuccess => Status is >= 200 and < 300;

    /// <summary>Worth trying again later: the API is down or busy, not refusing the file.</summary>
    public bool IsTemporary => Status is >= 500 or 408 or 429;
}

/// <summary>The Postgres queue of files from decrypted email. One row per file.</summary>
public interface IEncryptedMailOutbox
{
    /// <summary>Queues every file of the email; an email already queued is left as it is.</summary>
    Task QueueAsync(string gmailMessageId, IReadOnlyList<MailFile> files, DateTimeOffset now, CancellationToken cancellationToken);

    Task<IReadOnlyList<EncryptedFileJob>> GetDueAsync(int take, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>Keeps the API's answer and drops the stored file.</summary>
    Task MarkSentAsync(Guid id, ApiAnswer answer, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>A failed try: retried at <paramref name="retryAt"/>, or given up when it is null.</summary>
    Task MarkFailedAsync(Guid id, string error, ApiAnswer? answer, DateTimeOffset? retryAt, CancellationToken cancellationToken);
}

/// <summary>Uploads one file. Returns whatever the API answered; throws only when it did not answer at all.</summary>
public interface IEncryptedMailApi
{
    Task<ApiAnswer> UploadAsync(EncryptedFileJob file, CancellationToken cancellationToken);
}

/// <summary>Uploads queued files to the API and keeps its responses, retrying while the API is down.</summary>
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
        foreach (var job in await outbox.GetDueAsync(10, clock.GetUtcNow(), cancellationToken))
        {
            if (job.Content is null)
            {
                await outbox.MarkFailedAsync(job.Id, "The file is no longer stored.", null, null, cancellationToken);
                continue;
            }

            ApiAnswer? answer = null;
            string error;
            try
            {
                answer = await api.UploadAsync(job, cancellationToken);
                answer = answer with { Body = TextClip.Clip(answer.Body, MaxResponseLength) };
                if (answer.IsSuccess)
                {
                    await outbox.MarkSentAsync(job.Id, answer, clock.GetUtcNow(), cancellationToken);
                    sent++;
                    logger.LogInformation("Uploaded {File} of email {Email} ({Status})", job.FileName, job.GmailMessageId, answer.Status);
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
            await outbox.MarkFailedAsync(job.Id, error, answer, retryAt, cancellationToken);
            logger.LogWarning(
                "Uploading {File} of email {Email} failed (attempt {Attempts}){Final}: {Error}",
                job.FileName, job.GmailMessageId, attempts, retryAt is null ? ", giving up" : "", error);
        }

        return sent;
    }
}
