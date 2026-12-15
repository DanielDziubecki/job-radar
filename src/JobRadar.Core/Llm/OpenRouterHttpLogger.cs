using Microsoft.Extensions.Http.Logging;
using Microsoft.Extensions.Logging;

namespace JobRadar.Core.Llm;

/// <summary>
/// Replaces the default HttpClient loggers of the "OpenRouter" client, which log a failed request's exception
/// as is: its message and inner chain can hold remote response text. This one logs the method, path, status,
/// duration and, for a failure, only the exception's type name. Never headers, query or bodies.
/// </summary>
internal sealed partial class OpenRouterHttpLogger(ILogger<OpenRouterHttpLogger> logger) : IHttpClientLogger
{
    public object? LogRequestStart(HttpRequestMessage request) => null;

    public void LogRequestStop(object? context, HttpRequestMessage request, HttpResponseMessage response, TimeSpan elapsed)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(response);
        if (!logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        LogStop(logger, request.Method.Method, request.RequestUri?.AbsolutePath, (int)response.StatusCode, elapsed.TotalMilliseconds);
    }

    public void LogRequestFailed(object? context, HttpRequestMessage request, HttpResponseMessage? response, Exception exception, TimeSpan elapsed)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(exception);
        if (!logger.IsEnabled(LogLevel.Information))
        {
            return;
        }

        var failureType = exception.GetType().Name;
        LogFailed(logger, request.Method.Method, request.RequestUri?.AbsolutePath, failureType, elapsed.TotalMilliseconds);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "OpenRouter {Method} {Path} answered {StatusCode} after {ElapsedMilliseconds}ms")]
    private static partial void LogStop(ILogger logger, string method, string? path, int statusCode, double elapsedMilliseconds);

    [LoggerMessage(Level = LogLevel.Information, Message = "OpenRouter {Method} {Path} failed with {FailureType} after {ElapsedMilliseconds}ms")]
    private static partial void LogFailed(ILogger logger, string method, string? path, string failureType, double elapsedMilliseconds);
}
