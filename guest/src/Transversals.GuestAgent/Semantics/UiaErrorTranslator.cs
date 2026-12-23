namespace Transversals.GuestAgent.Semantics;

/// <summary>
/// Maps UI Automation client failures to the semantic errors callers see. The native client reports failures as
/// HRESULTs; .NET surfaces them as <see cref="System.Runtime.InteropServices.COMException"/> or, for HRESULTs it
/// knows, as a matching exception type (UIA_E_TIMEOUT is COR_E_TIMEOUT, so it can arrive as
/// <see cref="TimeoutException"/>). Classification is by HRESULT so either form, and an in-process provider's own
/// rethrown exception, is recognized. References no UI Automation types, so it runs where UIA is unavailable.
/// </summary>
internal static class UiaErrorTranslator
{
    /// <summary>UIA_E_TIMEOUT (equal to COR_E_TIMEOUT).</summary>
    internal const int TimeoutHResult = unchecked((int)0x80131505);

    /// <summary>UIA_E_ELEMENTNOTAVAILABLE.</summary>
    internal const int ElementNotAvailableHResult = unchecked((int)0x80040201);

    internal static bool IsTimeout(Exception error) =>
        error is not SemanticException && (error is TimeoutException || error.HResult == TimeoutHResult);

    internal static bool IsElementUnavailable(Exception error) =>
        error is not SemanticException && error.HResult == ElementNotAvailableHResult;

    internal static SemanticException Translate(Exception error, string message)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error switch
        {
            SemanticException semantic => semantic,
            _ when IsTimeout(error) => new SemanticOperationTimeoutException(message, error),
            _ when IsElementUnavailable(error) => new SemanticElementUnavailableException(message, error),
            UnauthorizedAccessException => new SemanticAccessException(message, error),
            _ => new SemanticBackendException(message, error),
        };
    }
}
