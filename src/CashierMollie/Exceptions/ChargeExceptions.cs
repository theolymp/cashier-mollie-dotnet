namespace CashierMollie.Exceptions;

/// <summary>
/// The outcome of a one-off charge is not known: the customer may or may not have been charged.
/// Repeat with the <b>same</b> key later; a new key would charge a second time.
/// </summary>
public class ChargeUnresolvedException : CashierException
{
    /// <summary>Creates the exception.</summary>
    public ChargeUnresolvedException() { }

    /// <summary>Creates the exception.</summary>
    public ChargeUnresolvedException(string message) : base(message) { }

    /// <summary>Creates the exception.</summary>
    public ChargeUnresolvedException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>The idempotency key was already used for another amount, currency, description or metadata.</summary>
public class ChargeConflictException : CashierException
{
    /// <summary>Creates the exception.</summary>
    public ChargeConflictException() { }

    /// <summary>Creates the exception.</summary>
    public ChargeConflictException(string message) : base(message) { }

    /// <summary>Creates the exception.</summary>
    public ChargeConflictException(string message, Exception inner) : base(message, inner) { }
}
