using System.Net.Http.Headers;
using Intellifer.Hub.Application;
using Microsoft.Extensions.Options;

namespace Intellifer.Hub.Infrastructure;

/// <summary>Uploads one decrypted file to ENCRYPTED_MAIL_API_URL as multipart/form-data and returns the answer.</summary>
public sealed class EncryptedMailApiClient(IHttpClientFactory httpClients, IOptions<EncryptedMailOptions> options) : IEncryptedMailApi
{
    public const string HttpClientName = "encrypted-mail-api";

    public async Task<ApiAnswer> UploadAsync(EncryptedFileJob file, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var content = new ByteArrayContent(file.Content ?? []);
        content.Headers.ContentType = MediaTypeHeaderValue.TryParse(file.ContentType, out var type)
            ? type
            : new MediaTypeHeaderValue("application/octet-stream");
        using var form = new MultipartFormDataContent { { content, settings.FileField, file.FileName } };

        using var request = new HttpRequestMessage(HttpMethod.Post, settings.ApiUrl) { Content = form };
        // The same id on every retry of this file, so the API can ignore a repeat.
        request.Headers.Add("X-Hub-Delivery", file.Id.ToString());
        request.Headers.TryAddWithoutValidation("X-Hub-Email-Id", file.GmailMessageId);
        if (!string.IsNullOrWhiteSpace(settings.ApiKey))
            request.Headers.TryAddWithoutValidation(settings.ApiKeyHeader, settings.ApiKey);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        using var response = await httpClients.CreateClient(HttpClientName).SendAsync(request, timeout.Token);
        return new ApiAnswer((int)response.StatusCode, await response.Content.ReadAsStringAsync(timeout.Token));
    }
}
