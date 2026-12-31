using System.Net;
using System.Security.Cryptography;
using System.Text;
using CashierMollie.Sample;
using Microsoft.Extensions.DependencyInjection;
using Mollie.Api.Client.Abstract;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;

namespace CashierMollie.Tests.Sample;

/// <summary>The sample's request signing, offline: Mollie.Api's real client, a captured request.</summary>
public sealed class MollieRequestSigningTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MollieApiRequests_AreSignedOnlyWithAKey(bool withKey)
    {
        var generator = new Ed25519KeyPairGenerator();
        generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var pair = generator.GenerateKeyPair();
        var pem = new StringWriter();
        using (var writer = new PemWriter(pem))
            writer.WriteObject(new Pkcs8Generator(pair.Private));

        var capture = new Capture();
        var services = new ServiceCollection();
        MollieRequestSigningHandler.AddMollieApi(services, o => o.ApiKey = "test_dummydummydummydummydummydummy",
            // As an environment variable often holds it: one line with literal \n.
            withKey ? pem.ToString().ReplaceLineEndings("\\n") : null);
        services.ConfigureHttpClientDefaults(b => b.ConfigurePrimaryHttpMessageHandler(() => capture));
        await using var provider = services.BuildServiceProvider();

        await Assert.ThrowsAnyAsync<Exception>(() =>
            provider.GetRequiredService<IPaymentClient>().GetPaymentAsync("tr_1", testmode: false));

        var request = capture.Request!;
        Assert.Equal(withKey, request.Headers.Contains("X-Client-Signature"));
        if (!withKey)
            return;

        string signedAt = request.Headers.GetValues("X-Client-Signed-At").Single();
        string idempotencyKey = request.Headers.TryGetValues("Idempotency-Key", out var keys) ? keys.Single() : "";
        string payload = string.Join("\n", "get", request.RequestUri!.AbsolutePath, "", signedAt, idempotencyKey,
            Convert.ToHexStringLower(SHA256.HashData([])));
        Assert.Equal("", request.RequestUri.Query);
        var verifier = new Ed25519Signer();
        verifier.Init(false, pair.Public);
        byte[] bytes = Encoding.UTF8.GetBytes(payload);
        verifier.BlockUpdate(bytes, 0, bytes.Length);
        Assert.True(verifier.VerifySignature(
            Convert.FromBase64String(request.Headers.GetValues("X-Client-Signature").Single())));
    }

    [Fact]
    public void AKeyThatCannotBeRead_IsNotEchoed()
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => MollieRequestSigningHandler.ReadKey("sehr-geheim"));
        Assert.DoesNotContain("sehr-geheim", error.ToString(), StringComparison.Ordinal);
    }

    private sealed class Capture : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
        }
    }
}
