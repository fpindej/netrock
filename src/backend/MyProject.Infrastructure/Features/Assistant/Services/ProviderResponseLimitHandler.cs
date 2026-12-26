namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>Bounds provider responses before an SDK can parse or buffer them, including error bodies.</summary>
internal sealed class ProviderResponseLimitHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        try
        {
            var content = response.Content;
            if (content.Headers.ContentLength > ProviderResponseStream.MaxBytes)
            {
                throw new IOException("Assistant response exceeded the byte limit.");
            }

            var source = await content.ReadAsStreamAsync(cancellationToken);
            // The chat SDK stops enumeration at [DONE] but otherwise treats bare EOF as success.
            // Let it parse the SSE protocol while rejecting truncated streams at the transport.
            var rejectEof = response.IsSuccessStatusCode
                && request.RequestUri!.AbsolutePath.EndsWith("/v1/chat/completions", StringComparison.Ordinal);
            response.Content = new StreamContent(new ProviderResponseStream(source, content, rejectEof));
            foreach (var header in content.Headers.NonValidated)
            {
                response.Content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }

            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }
}
