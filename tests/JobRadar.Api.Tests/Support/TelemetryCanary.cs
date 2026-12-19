using System.Text;
using Xunit.Sdk;

namespace JobRadar.Api.Tests.Support;

/// <summary>
/// A fresh, unique marker a test plants in content (an exception message, a query parameter, a request body, a log
/// value) and then proves absent from everything telemetry wrote: every request an <see cref="OtlpTestReceiver"/> got
/// (raw bytes and decoded span and log values) and captured stdout/stderr. A failure names where the canary was found,
/// never the content around it.
/// </summary>
public sealed class TelemetryCanary
{
    private TelemetryCanary(string value) => Value = value;

    /// <summary>The canary text; plant it wherever content could leak from.</summary>
    public string Value { get; }

    /// <summary>A new canary, distinct from every other one.</summary>
    public static TelemetryCanary Create() => new($"canary{Guid.NewGuid():N}");

    /// <inheritdoc />
    public override string ToString() => Value;

    /// <summary>Fails when the canary's UTF-8 bytes appear in any request one of <paramref name="receivers"/> got.</summary>
    public void AssertAbsentFrom(params OtlpTestReceiver[] receivers)
    {
        ArgumentNullException.ThrowIfNull(receivers);
        var bytes = Encoding.UTF8.GetBytes(Value);
        foreach (var receiver in receivers)
        {
            foreach (var request in receiver.Requests)
            {
                if (request.Body.AsSpan().IndexOf(bytes) >= 0)
                {
                    throw FoundIn($"the request body to {receiver.BaseUrl}{request.Path}");
                }

                if (request.Headers.Any(h => h.Key.Contains(Value, StringComparison.Ordinal) || h.Value.Contains(Value, StringComparison.Ordinal)))
                {
                    throw FoundIn($"the request headers to {receiver.BaseUrl}{request.Path}");
                }
            }

            if (Otlp.DetailedSpans(receiver.On("/v1/traces")).Any(s => s.AllValues.Any(Contains)))
            {
                throw FoundIn($"a decoded span value at {receiver.BaseUrl}/v1/traces");
            }

            if (Otlp.DetailedLogs(receiver.On("/v1/logs")).Any(l => l.AllValues.Any(Contains)))
            {
                throw FoundIn($"a decoded log value at {receiver.BaseUrl}/v1/logs");
            }
        }
    }

    /// <summary>Fails when the canary appears in what <paramref name="output"/> captured.</summary>
    public void AssertAbsentFrom(CapturedConsole output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (Contains(output.StandardOutput))
        {
            throw FoundIn("captured stdout");
        }

        if (Contains(output.StandardError))
        {
            throw FoundIn("captured stderr");
        }
    }

    private bool Contains(string text) => text.Contains(Value, StringComparison.Ordinal);

    private static XunitException FoundIn(string location) =>
        new($"The telemetry canary was found in {location}.");
}

/// <summary>
/// Redirects <see cref="Console.Out"/> and <see cref="Console.Error"/> until disposed. Create it before a host is
/// built (the console logger takes its writer then) and dispose it after the host, so its last lines are kept.
/// Console output is process-wide: use it only in the non-parallel host collection.
/// </summary>
public sealed class CapturedConsole : IDisposable
{
    private readonly TextWriter _previousOut = Console.Out;
    private readonly TextWriter _previousError = Console.Error;
    private readonly StringWriter _out = new();
    private readonly StringWriter _error = new();

    // TextWriter.Synchronized locks on the wrapper itself, so reads lock on the same object.
    private readonly TextWriter _syncOut;
    private readonly TextWriter _syncError;

    public CapturedConsole()
    {
        _syncOut = TextWriter.Synchronized(_out);
        _syncError = TextWriter.Synchronized(_error);
        Console.SetOut(_syncOut);
        Console.SetError(_syncError);
    }

    /// <summary>Everything written to stdout so far.</summary>
    public string StandardOutput
    {
        get
        {
            lock (_syncOut)
            {
                return _out.ToString();
            }
        }
    }

    /// <summary>Everything written to stderr so far.</summary>
    public string StandardError
    {
        get
        {
            lock (_syncError)
            {
                return _error.ToString();
            }
        }
    }

    /// <summary>The stdout lines so far.</summary>
    public IReadOnlyList<string> Lines => StandardOutput.Split('\n').Select(line => line.TrimEnd('\r')).ToList();

    public void Dispose()
    {
        Console.SetOut(_previousOut);
        Console.SetError(_previousError);
    }
}
