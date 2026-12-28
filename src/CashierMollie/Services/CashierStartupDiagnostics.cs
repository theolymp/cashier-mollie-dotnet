using CashierMollie.Exceptions;
using CashierMollie.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CashierMollie.Services;

/// <summary>
/// Emits one-off diagnostics at application startup so consumers can see which billing semantics
/// they are actually running, and are warned about a webhook URL Mollie cannot call back.
/// </summary>
/// <remarks>
/// It also asks Mollie once, in the background, whether the API key is accepted, and logs
/// <see cref="LogLevel.Critical"/> if it is not: an application with nothing due would otherwise
/// run for weeks on a revoked key.
///
/// Both checks exist because the failure modes are silent. The billing engine is chosen by a
/// default, so a consumer who never sets it runs semantics they never picked -- and the two engines
/// differ in how a failed payment is retried. The webhook URL falls back to the local
/// <see cref="CashierMollieOptions.WebhookPath"/>, which is relative; Mollie requires an absolute
/// URL, so that combination only fails once real payments start.
///
/// Scope, because a clean startup log is easy to over-read: this checks
/// <see cref="CashierMollieOptions.EffectiveWebhookUrl"/>, which is the value this library sends on
/// every call it makes. A consumer that also calls the Mollie API directly supplies its own webhook
/// URL on those calls, and this diagnostic cannot see it. That is a real configuration, not a
/// hypothetical one, so the absence of a warning here says nothing about such calls.
/// </remarks>
public sealed partial class CashierStartupDiagnostics : IHostedService
{
    private readonly CashierMollieOptions _options;
    private readonly ILogger<CashierStartupDiagnostics> _logger;
    private readonly IServiceScopeFactory? _scopeFactory;

    /// <summary>Initializes a new instance of <see cref="CashierStartupDiagnostics"/>.</summary>
    /// <param name="options">CashierMollie configuration options.</param>
    /// <param name="logger">Logger instance for diagnostic output.</param>
    /// <param name="scopeFactory">Resolves the Mollie client for the API key check.</param>
    public CashierStartupDiagnostics(
        IOptions<CashierMollieOptions> options,
        ILogger<CashierStartupDiagnostics> logger,
        IServiceScopeFactory? scopeFactory = null)
    {
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Runs the startup diagnostics.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Pass the enum, not BillingEngine.ToString(): an argument is evaluated at the call site
        // even when the level is disabled, so formatting here would cost an allocation on every
        // startup regardless of configuration (CA1873). The generated method formats it lazily,
        // inside its own IsEnabled check.
        LogBillingEngine(_options.BillingEngine);

        // Must be http(s), not merely "absolute": on Unix, Uri.TryCreate parses a leading-slash
        // path such as "/api/billing/webhook" as an absolute file:/// URI and returns true, so an
        // UriKind.Absolute check alone silently never fires on Linux -- exactly where this runs.
        var effective = _options.EffectiveWebhookUrl;
        var isCallableByMollie =
            Uri.TryCreate(effective, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

        if (!isCallableByMollie)
        {
            // Two distinct causes with two distinct fixes: an unset WebhookUrl silently falls back
            // to the local (relative) WebhookPath, whereas a set-but-unusable value is a typo.
            if (string.IsNullOrEmpty(_options.WebhookUrl))
            {
                LogWebhookUrlMissing(effective);
            }
            else
            {
                LogWebhookUrlNotAbsolute(_options.WebhookUrl);
            }
        }

        // Not awaited: a slow or unreachable Mollie must not delay the start.
        if (_scopeFactory is not null)
            _ = Task.Run(CheckApiKeyAsync, CancellationToken.None);

        return Task.CompletedTask;
    }

    private async Task CheckApiKeyAsync()
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var scope = _scopeFactory!.CreateScope();
            // A payment that cannot exist: "not found" proves the key is accepted.
            await scope.ServiceProvider.GetRequiredService<IMollieClientService>()
                .GetPaymentAsync("tr_cashierkeycheck", timeout.Token);
        }
        catch (Exception ex) when (MollieCredentialsRejectedException.IsRejection(ex))
        {
            LogApiKeyRejected(ex);
        }
        catch (Exception ex)
        {
            LogApiKeyNotChecked(ex);
        }
    }

    /// <summary>No-op; diagnostics run at startup only.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    [LoggerMessage(Level = LogLevel.Critical,
        Message = "Mollie rejected the API key (CashierMollie:ApiKey), or it requires signed requests: "
            + "no payment will work until this is fixed")]
    private partial void LogApiKeyRejected(Exception ex);

    // Debug: "not found" is the good answer, and an unreachable Mollie shows up on the first real call.
    [LoggerMessage(Level = LogLevel.Debug, Message = "API key check finished without a rejection")]
    private partial void LogApiKeyNotChecked(Exception ex);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "CashierMollie billing engine: {BillingEngine}. This determines how failed payments are retried; set CashierMollie:BillingEngine explicitly to avoid depending on the default.")]
    private partial void LogBillingEngine(BillingEngineType billingEngine);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "CashierMollie:WebhookUrl is not configured, so the relative path '{EffectiveWebhookUrl}' would be sent to Mollie instead. Mollie requires an absolute http(s) URL and cannot call back, so payment status updates will never arrive. Set CashierMollie:WebhookUrl to the full public URL; its path component must match CashierMollie:WebhookPath.")]
    private partial void LogWebhookUrlMissing(string effectiveWebhookUrl);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "CashierMollie:WebhookUrl is set to '{WebhookUrl}', which is not an absolute http(s) URL. Mollie cannot call back, so payment status updates will never arrive. Use the full public URL, e.g. https://example.com/cashier/webhook.")]
    private partial void LogWebhookUrlNotAbsolute(string webhookUrl);
}
