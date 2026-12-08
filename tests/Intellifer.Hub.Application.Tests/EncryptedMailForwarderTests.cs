using Intellifer.Hub.Application;
using Microsoft.Extensions.Logging.Abstractions;

namespace Intellifer.Hub.Application.Tests;

public sealed class EncryptedMailForwarderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 5, 0, 0, TimeSpan.Zero);
    private const string Fields = "bom_file=bom,verification_result_file=verification,tc_extracted_file=tc_extracted";
    private readonly Outbox _outbox = new();
    private readonly Api _api = new();

    [Fact]
    public async Task All_files_of_an_email_go_in_one_request_each_in_its_field()
    {
        _outbox.Due.Add(Email());
        _api.Answers.Enqueue(new ApiAnswer(200, "{\"false_negatives\":[]}"));

        Assert.Equal(1, await Forwarder().RunOnceAsync(CancellationToken.None));

        var (email, parts) = Assert.Single(_api.Uploads);
        Assert.Equal("gmail-1", email);
        Assert.Equal(
            ["bom_file=Crane_BOM_14800.xlsx", "verification_result_file=Verification_Result.xlsx", "tc_extracted_file=TC_Extracted_14800.csv"],
            parts.Select(part => $"{part.Field}={part.File.FileName}"));
        var (sentEmail, answer) = Assert.Single(_outbox.Sent);
        Assert.Equal(("gmail-1", 200, "{\"false_negatives\":[]}"), (sentEmail, answer.Status, answer.Body));
    }

    [Fact]
    public async Task Missing_file_for_a_field_is_not_sent_and_says_why()
    {
        _outbox.Due.Add(Email() with { Files = Email().Files.Take(2).ToList() });

        await Forwarder().RunOnceAsync(CancellationToken.None);

        Assert.Empty(_api.Uploads);
        var failure = Assert.Single(_outbox.Failed);
        Assert.Null(failure.RetryAt);
        Assert.Contains("No file for tc_extracted_file", failure.Error);
    }

    [Fact]
    public void A_file_matching_two_fields_or_a_field_matching_two_files_is_refused()
    {
        var files = new[] { File("bom_verification.xlsx"), File("tc_extracted.csv") };
        Assert.Contains("matches several fields", UploadFields.Match("bom_file=bom,verification_result_file=verification", files).Error);
        Assert.Contains("Several files", UploadFields.Match("bom_file=.", [File("a.xlsx"), File("b.xlsx")]).Error);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(429)]
    public async Task Outage_or_busy_api_is_retried(int status)
    {
        _outbox.Due.Add(Email());
        _api.Answers.Enqueue(new ApiAnswer(status, "try later"));

        await Forwarder().RunOnceAsync(CancellationToken.None);

        var failure = Assert.Single(_outbox.Failed);
        Assert.Equal(Now.AddMinutes(1), failure.RetryAt);
        Assert.Equal("try later", failure.Answer!.Body);
    }

    [Fact]
    public async Task Refusal_keeps_the_response_and_is_not_retried()
    {
        _outbox.Due.Add(Email());
        _api.Answers.Enqueue(new ApiAnswer(422, "{\"detail\":\"bad file\"}"));

        await Forwarder().RunOnceAsync(CancellationToken.None);

        var failure = Assert.Single(_outbox.Failed);
        Assert.Null(failure.RetryAt);
        Assert.Equal((422, "{\"detail\":\"bad file\"}"), (failure.Answer!.Status, failure.Answer.Body));
    }

    [Fact]
    public async Task No_answer_is_retried_until_the_last_attempt()
    {
        _api.Failure = new HttpRequestException("Connection refused");
        _outbox.Due.Add(Email());
        _outbox.Due.Add(Email("gmail-2") with { Attempts = EncryptedMailForwarder.MaxAttempts - 1 });

        await Forwarder().RunOnceAsync(CancellationToken.None);

        Assert.Equal([Now.AddMinutes(1), null], _outbox.Failed.Select(failure => failure.RetryAt));
        Assert.All(_outbox.Failed, failure => Assert.Contains("Connection refused", failure.Error));
    }

    [Fact]
    public async Task Without_an_api_address_files_wait()
    {
        _outbox.Due.Add(Email());

        Assert.Equal(0, await Forwarder(url: "").RunOnceAsync(CancellationToken.None));

        Assert.Empty(_api.Uploads);
        Assert.Empty(_outbox.Failed);
    }

    private static EncryptedFile File(string name) => new(Guid.NewGuid(), name, "application/octet-stream", [1]);

    private static EncryptedUploadJob Email(string id = "gmail-1") => new(
        id,
        [File("Crane_BOM_14800.xlsx"), File("Verification_Result.xlsx"), File("TC_Extracted_14800.csv")],
        0);

    private EncryptedMailForwarder Forwarder(string url = "http://192.168.1.13:8090/api/verify-false-negatives?format=json") => new(
        _outbox,
        _api,
        Microsoft.Extensions.Options.Options.Create(new EncryptedMailOptions { ApiUrl = url, FileFields = Fields }),
        new FixedClock(),
        NullLogger<EncryptedMailForwarder>.Instance);

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Api : IEncryptedMailApi
    {
        public Exception? Failure { get; set; }
        public Queue<ApiAnswer> Answers { get; } = [];
        public List<(string Email, IReadOnlyList<UploadPart> Parts)> Uploads { get; } = [];

        public Task<ApiAnswer> UploadAsync(string gmailMessageId, IReadOnlyList<UploadPart> parts, CancellationToken cancellationToken)
        {
            if (Failure is not null)
                return Task.FromException<ApiAnswer>(Failure);
            Uploads.Add((gmailMessageId, parts));
            return Task.FromResult(Answers.Dequeue());
        }
    }

    private sealed class Outbox : IEncryptedMailOutbox
    {
        public List<EncryptedUploadJob> Due { get; } = [];
        public List<(string Email, ApiAnswer Answer)> Sent { get; } = [];
        public List<(string Email, string Error, ApiAnswer? Answer, DateTimeOffset? RetryAt)> Failed { get; } = [];

        public Task<EncryptedUploadResult?> GetResultAsync(string gmailMessageId, CancellationToken cancellationToken) =>
            Task.FromResult<EncryptedUploadResult?>(null);

        public Task QueueAsync(string gmailMessageId, IReadOnlyList<MailFile> files, DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<EncryptedUploadJob>> GetDueAsync(int take, DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<EncryptedUploadJob>>(Due.ToList());

        public Task MarkSentAsync(string gmailMessageId, ApiAnswer answer, DateTimeOffset now, CancellationToken cancellationToken)
        {
            Sent.Add((gmailMessageId, answer));
            return Task.CompletedTask;
        }

        public Task MarkFailedAsync(string gmailMessageId, string error, ApiAnswer? answer, DateTimeOffset? retryAt, CancellationToken cancellationToken)
        {
            Failed.Add((gmailMessageId, error, answer, retryAt));
            return Task.CompletedTask;
        }
    }
}
