using System.Text.Json;
using Moav.Contracts.Catalog;

namespace Moav.Application.Catalog;

/// <summary>Prepared validators of one registered operation.</summary>
public sealed class OperationPlan
{
    private readonly bool declaresNullOutput;

    internal OperationPlan(OperationDescriptor descriptor, ReportSchema input, ReportSchema output, string sourceRevision, string fingerprint)
    {
        Descriptor = descriptor;
        Input = input;
        Output = output;
        SourceRevision = sourceRevision;
        Fingerprint = fingerprint;
        declaresNullOutput = NullDeclaration.IsDeclared(output.Document);
    }

    /// <summary>The descriptor.</summary>
    public OperationDescriptor Descriptor { get; }

    /// <summary>Prepared input validator.</summary>
    public ReportSchema Input { get; }

    /// <summary>Prepared output validator. Use <see cref="ValidateOutput"/> to validate results.</summary>
    public ReportSchema Output { get; }

    /// <summary>Source revision.</summary>
    public string SourceRevision { get; }

    /// <summary>Hash of the descriptor and both schema documents, pinned by accepted work.</summary>
    public string Fingerprint { get; }

    /// <summary>Work with equal keys shares concurrency slots.</summary>
    public string ConcurrencyKey => Descriptor.Concurrency?.Group is { } group
        ? $"{Descriptor.ProviderId}/group/{group}"
        : $"{Descriptor.ProviderId}/operation/{Descriptor.Id}";

    /// <summary>Executions allowed at once.</summary>
    public int ConcurrencyLimit => Descriptor.Concurrency?.Limit ?? 1;

    /// <summary>Returns null when <paramref name="input"/> is valid, otherwise a bounded reason.</summary>
    public string? ValidateInput(JsonElement input) =>
        input.ValueKind == JsonValueKind.Undefined ? "Input is required." : Input.Validate(input);

    /// <summary>
    /// Returns null when <paramref name="output"/> is valid, otherwise a bounded reason. A null output additionally requires
    /// the schema to declare null, so an unconstrained schema never turns a missing result into success.
    /// </summary>
    public string? ValidateOutput(JsonElement output) => output.ValueKind switch
    {
        JsonValueKind.Undefined => "Output is missing.",
        JsonValueKind.Null when !declaresNullOutput => "The output schema does not declare a null output.",
        _ => Output.Validate(output),
    };
}
