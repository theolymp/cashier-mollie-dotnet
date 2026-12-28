namespace CashierMollie.Exceptions;

/// <summary>
/// Mollie rejected the API key (401 or 403). Nothing was charged and nothing is marked as done;
/// every further call fails the same way until the key is fixed.
/// </summary>
public class MollieCredentialsRejectedException : CashierException
{
    private const string Text = "Mollie rejected the call (401/403): wrong API key (CashierMollie:ApiKey), "
        + "or a key that requires signed requests. Nothing was charged.";

    /// <summary>Creates the exception.</summary>
    public MollieCredentialsRejectedException() : base(Text) { }

    /// <summary>Creates the exception with a message.</summary>
    public MollieCredentialsRejectedException(string message) : base(message) { }

    /// <summary>Creates the exception with a message and Mollie's own error.</summary>
    public MollieCredentialsRejectedException(string message, Exception inner) : base(message, inner) { }

    internal MollieCredentialsRejectedException(Exception inner) : base(Text, inner) { }

    internal static bool IsRejection(Exception ex) => ex switch
    {
        Mollie.Api.Client.MollieApiException { Details.Status: 401 or 403 } => true,
        Testing.FakeMollieException { Status: 401 or 403 } => true,
        _ => false,
    };
}
