namespace Moav.Provider.Testing;

/// <summary>One conformance finding. Contains no times, session IDs or other run-dependent values.</summary>
/// <param name="Code">Stable dotted code, such as <c>report.value.type</c>.</param>
/// <param name="Subject">The catalog item or lifecycle member concerned.</param>
/// <param name="Message">What is wrong.</param>
public sealed record ConformanceDiagnostic(string Code, string Subject, string Message)
{
    /// <inheritdoc />
    public override string ToString() => $"{Code} [{Subject}]: {Message}";
}

/// <summary>The findings of one or more checks, in the order they were first found and without repetition.</summary>
public sealed class ConformanceResult
{
    internal ConformanceResult(IEnumerable<ConformanceDiagnostic> diagnostics) =>
        Diagnostics = Array.AsReadOnly(diagnostics.Distinct().ToArray());

    /// <summary>Findings. Empty when the provider conforms.</summary>
    public IReadOnlyList<ConformanceDiagnostic> Diagnostics { get; }

    /// <summary>True when nothing was found.</summary>
    public bool Passed => Diagnostics.Count == 0;

    /// <summary>Throws <see cref="ConformanceException"/> listing every finding, so any test framework can assert.</summary>
    public void EnsurePassed()
    {
        if (!Passed)
        {
            throw new ConformanceException(Diagnostics);
        }
    }
}

/// <summary>Thrown by <see cref="ConformanceResult.EnsurePassed"/>.</summary>
public sealed class ConformanceException : Exception
{
    /// <summary>Creates the exception from findings.</summary>
    public ConformanceException(IReadOnlyList<ConformanceDiagnostic> diagnostics)
        : base(string.Join(Environment.NewLine, diagnostics ?? [])) => Diagnostics = diagnostics ?? [];

    /// <summary>Creates the exception without findings.</summary>
    public ConformanceException()
        : this(Array.Empty<ConformanceDiagnostic>())
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public ConformanceException(string message)
        : base(message) => Diagnostics = [];

    /// <summary>Creates the exception with a message and cause.</summary>
    public ConformanceException(string message, Exception innerException)
        : base(message, innerException) => Diagnostics = [];

    /// <summary>The findings.</summary>
    public IReadOnlyList<ConformanceDiagnostic> Diagnostics { get; }
}
