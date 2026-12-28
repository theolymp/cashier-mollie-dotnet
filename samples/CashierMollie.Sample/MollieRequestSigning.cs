using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Mollie.Api;
using Mollie.Api.Options;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.OpenSsl;

namespace CashierMollie.Sample;

/// <summary>
/// Mollie request signing (https://docs.mollie.com/reference/request-signing). A key created together
/// with a public key only accepts signed requests; unsigned ones are answered with 401.
/// CashierMollie does not own the HTTP client, so the application signs on Mollie.Api's clients, which
/// covers the library's calls too.
/// </summary>
public sealed class MollieRequestSigningHandler(Ed25519PrivateKeyParameters key, TimeProvider clock)
    : DelegatingHandler
{
    /// <summary>
    /// <c>AddMollieApi</c>, plus this handler on every client that call registered when a private key
    /// (PKCS#8 PEM) is given. Without one, exactly <c>AddMollieApi</c>.
    /// </summary>
    public static void AddMollieApi(IServiceCollection services, Action<MollieOptions> configure, string? privateKeyPem)
    {
        int before = services.Count;
        services.AddMollieApi(configure);
        if (string.IsNullOrWhiteSpace(privateKeyPem))
            return;

        var key = ReadKey(privateKeyPem);
        // AddHttpClient<TInterface, TImpl> names its client after TInterface.
        var clients = services.Skip(before).Select(d => d.ServiceType)
            .Where(t => t.IsInterface && t.Namespace == "Mollie.Api.Client.Abstract")
            .Select(t => t.Name).Distinct().ToList();
        if (clients.Count == 0)
            throw new InvalidOperationException("AddMollieApi registered no client that could be signed.");

        foreach (string name in clients)
        {
            services.AddHttpClient(name).AddHttpMessageHandler(sp =>
                new MollieRequestSigningHandler(key, sp.GetService<TimeProvider>() ?? TimeProvider.System));
        }
    }

    /// <summary>Reads the PEM; a value on one line with literal <c>\n</c> works too. Never echoes it.</summary>
    public static Ed25519PrivateKeyParameters ReadKey(string pem)
    {
        object? parsed = null;
        try
        {
            using var reader = new StringReader(pem.Trim().Replace("\\n", "\n"));
            parsed = new PemReader(reader).ReadObject();
        }
        catch (Exception)
        {
            // The parser's message may quote the input.
        }

        return parsed as Ed25519PrivateKeyParameters ?? throw new InvalidOperationException(
            "CashierMollie:RequestSigningPrivateKey is not an Ed25519 private key in PEM format.");
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri
            ?? throw new InvalidOperationException("A request without a URI cannot be signed.");
        byte[] body = [];
        if (request.Content is not null)
        {
            // Buffered, so the hashed bytes are the bytes that are sent.
            await request.Content.LoadIntoBufferAsync(cancellationToken);
            body = await request.Content.ReadAsByteArrayAsync(cancellationToken);
        }

        string signedAt = clock.GetUtcNow().UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        string idempotencyKey = request.Headers.TryGetValues("Idempotency-Key", out var values)
            ? values.First()
            : "";
        string payload = string.Join("\n",
            request.Method.Method.ToLowerInvariant(),
            uri.AbsolutePath,
            CanonicalQuery(uri.Query),
            signedAt,
            idempotencyKey,
            Convert.ToHexStringLower(SHA256.HashData(body)));

        var signer = new Ed25519Signer();
        signer.Init(true, key);
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        signer.BlockUpdate(bytes, 0, bytes.Length);

        request.Headers.Remove("X-Client-Signature");
        request.Headers.Remove("X-Client-Signed-At");
        request.Headers.Add("X-Client-Signature", Convert.ToBase64String(signer.GenerateSignature()));
        request.Headers.Add("X-Client-Signed-At", signedAt);
        return await base.SendAsync(request, cancellationToken);
    }

    /// <summary>Sorted by the raw key, then encoded like JavaScript's <c>encodeURIComponent</c>.</summary>
    private static string CanonicalQuery(string query) => string.Join("&", query.TrimStart('?')
        .Split('&', StringSplitOptions.RemoveEmptyEntries)
        .Select(part => part.Split('=', 2))
        .Select(p => (Key: Decode(p[0]), Value: p.Length > 1 ? Decode(p[1]) : ""))
        .OrderBy(p => p.Key, StringComparer.Ordinal).ThenBy(p => p.Value, StringComparer.Ordinal)
        .Select(p => $"{Encode(p.Key)}={Encode(p.Value)}"));

    private static string Decode(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));

    // EscapeDataString also escapes ! * ' ( ), which encodeURIComponent keeps.
    private static string Encode(string value) => Uri.EscapeDataString(value)
        .Replace("%21", "!").Replace("%2A", "*").Replace("%27", "'").Replace("%28", "(").Replace("%29", ")");
}
