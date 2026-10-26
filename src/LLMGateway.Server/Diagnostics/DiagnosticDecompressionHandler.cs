using System.IO.Compression;
using LLMGateway.Core.Diagnostics;

namespace LLMGateway.Server.Diagnostics;

/// <summary>Decode only diagnostic requests so error inspection also works for compressed upstream streams.</summary>
public sealed class DiagnosticDecompressionHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (DiagnosticExecution.Current is null || response.Content.Headers.ContentEncoding.Count == 0) return response;
        var encodings = response.Content.Headers.ContentEncoding.Select(e => e.ToLowerInvariant()).ToArray();
        if (encodings.Any(e => e is not ("gzip" or "br" or "deflate" or "identity"))) return response;
        var original = response.Content;
        try
        {
            Stream stream = await original.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            foreach (var encoding in encodings.Reverse())
                stream = encoding switch
                {
                    "gzip" => new GZipStream(stream, CompressionMode.Decompress),
                    "br" => new BrotliStream(stream, CompressionMode.Decompress),
                    "deflate" => new DeflateStream(stream, CompressionMode.Decompress),
                    _ => stream
                };
            var content = new OwnedStreamContent(stream, original);
            foreach (var header in original.Headers)
                if (!header.Key.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase) && !header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                    content.Headers.TryAddWithoutValidation(header.Key, header.Value);
            response.Content = content;
            return response;
        }
        catch { response.Dispose(); throw; }
    }

    private sealed class OwnedStreamContent(Stream stream, HttpContent original) : StreamContent(stream)
    {
        protected override void Dispose(bool disposing)
        {
            try { base.Dispose(disposing); }
            finally { if (disposing) original.Dispose(); }
        }
    }
}
