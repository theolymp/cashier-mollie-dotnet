using Mollie.Api.Models;

namespace CashierMollie.Tests.TestHelpers;

/// <summary>A successful Mollie.Api 5 result, for substitutes of the Mollie.Api clients.</summary>
internal static class MollieOk
{
    public static MollieResult<T> Of<T>(T data) => new() { Success = true, Data = data };
}
