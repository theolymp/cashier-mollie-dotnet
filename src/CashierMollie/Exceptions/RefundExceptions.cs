namespace CashierMollie.Exceptions;

/// <summary>
/// A refund is stored and booked, but it is not known whether Mollie made it, or it has not been
/// sent yet. Repeat with the <b>same</b> key later, or leave it to the recovery job; a new key
/// would refund a second time.
/// </summary>
public class RefundPendingException : CashierException
{
    /// <summary>Creates the exception.</summary>
    public RefundPendingException() { }

    /// <summary>Creates the exception.</summary>
    public RefundPendingException(string message) : base(message) { }

    /// <summary>Creates the exception.</summary>
    public RefundPendingException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>The idempotency key was already used on this payment for another amount or description.</summary>
public class RefundConflictException : CashierException
{
    /// <summary>Creates the exception.</summary>
    public RefundConflictException() { }

    /// <summary>Creates the exception.</summary>
    public RefundConflictException(string message) : base(message) { }

    /// <summary>Creates the exception.</summary>
    public RefundConflictException(string message, Exception inner) : base(message, inner) { }
}
