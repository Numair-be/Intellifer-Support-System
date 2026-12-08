using Intellifer.Hub.Application;
using Microsoft.Extensions.Logging.Abstractions;

namespace Intellifer.Hub.Application.Tests;

public sealed class EncryptedMailForwarderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 5, 0, 0, TimeSpan.Zero);
    private readonly Outbox _outbox = new();
    private readonly Api _api = new();

    [Fact]
    public async Task File_is_uploaded_and_the_response_kept()
    {
        var job = File();
        _outbox.Due.Add(job);
        _api.Answers.Enqueue(new ApiAnswer(200, "{\"status\":\"processed\"}"));

        Assert.Equal(1, await Forwarder().RunOnceAsync(CancellationToken.None));

        Assert.Same(job, Assert.Single(_api.Uploaded));
        var (id, answer) = Assert.Single(_outbox.Sent);
        Assert.Equal((job.Id, 200, "{\"status\":\"processed\"}"), (id, answer.Status, answer.Body));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(429)]
    public async Task Outage_or_busy_api_is_retried(int status)
    {
        _outbox.Due.Add(File());
        _api.Answers.Enqueue(new ApiAnswer(status, "try later"));

        await Forwarder().RunOnceAsync(CancellationToken.None);

        var failure = Assert.Single(_outbox.Failed);
        Assert.Equal(Now.AddMinutes(1), failure.RetryAt);
        Assert.Equal("try later", failure.Answer!.Body);
    }

    [Fact]
    public async Task Refused_file_keeps_the_response_and_is_not_retried()
    {
        _outbox.Due.Add(File());
        _api.Answers.Enqueue(new ApiAnswer(400, "{\"error\":\"unsupported file\"}"));

        await Forwarder().RunOnceAsync(CancellationToken.None);

        var failure = Assert.Single(_outbox.Failed);
        Assert.Null(failure.RetryAt);
        Assert.Equal((400, "{\"error\":\"unsupported file\"}"), (failure.Answer!.Status, failure.Answer.Body));
    }

    [Fact]
    public async Task No_answer_is_retried_until_the_last_attempt()
    {
        _api.Failure = new HttpRequestException("Connection refused");
        _outbox.Due.Add(File());
        _outbox.Due.Add(File(attempts: EncryptedMailForwarder.MaxAttempts - 1));

        await Forwarder().RunOnceAsync(CancellationToken.None);

        Assert.Equal([Now.AddMinutes(1), null], _outbox.Failed.Select(failure => failure.RetryAt));
        Assert.All(_outbox.Failed, failure => Assert.Contains("Connection refused", failure.Error));
    }

    [Fact]
    public async Task Without_an_api_address_files_wait()
    {
        _outbox.Due.Add(File());

        Assert.Equal(0, await Forwarder(url: "").RunOnceAsync(CancellationToken.None));

        Assert.Empty(_api.Uploaded);
        Assert.Empty(_outbox.Failed);
    }

    private static EncryptedFileJob File(int attempts = 0) =>
        new(Guid.NewGuid(), "gmail-1", "report.xml", "text/xml", "<x/>"u8.ToArray(), attempts);

    private EncryptedMailForwarder Forwarder(string url = "https://api.example.com/upload") => new(
        _outbox,
        _api,
        Microsoft.Extensions.Options.Options.Create(new EncryptedMailOptions { ApiUrl = url }),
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
        public List<EncryptedFileJob> Uploaded { get; } = [];

        public Task<ApiAnswer> UploadAsync(EncryptedFileJob file, CancellationToken cancellationToken)
        {
            if (Failure is not null)
                return Task.FromException<ApiAnswer>(Failure);
            Uploaded.Add(file);
            return Task.FromResult(Answers.Dequeue());
        }
    }

    private sealed class Outbox : IEncryptedMailOutbox
    {
        public List<EncryptedFileJob> Due { get; } = [];
        public List<(Guid, ApiAnswer)> Sent { get; } = [];
        public List<(Guid Id, string Error, ApiAnswer? Answer, DateTimeOffset? RetryAt)> Failed { get; } = [];

        public Task QueueAsync(string gmailMessageId, IReadOnlyList<MailFile> files, DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.CompletedTask;

        public Task<IReadOnlyList<EncryptedFileJob>> GetDueAsync(int take, DateTimeOffset now, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<EncryptedFileJob>>(Due.ToList());

        public Task MarkSentAsync(Guid id, ApiAnswer answer, DateTimeOffset now, CancellationToken cancellationToken)
        {
            Sent.Add((id, answer));
            return Task.CompletedTask;
        }

        public Task MarkFailedAsync(Guid id, string error, ApiAnswer? answer, DateTimeOffset? retryAt, CancellationToken cancellationToken)
        {
            Failed.Add((id, error, answer, retryAt));
            return Task.CompletedTask;
        }
    }
}
