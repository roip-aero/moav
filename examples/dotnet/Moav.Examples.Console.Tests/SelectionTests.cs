using Moav.Contracts.Catalog;

namespace Moav.Examples.Console.Tests;

public sealed class SelectionTests
{
    [Fact]
    public void Selects_the_report_of_the_first_numeric_signal_with_all_its_signals()
    {
        var catalog = Catalog(
            [Report("one.text"), Report("one.mixed")],
            [
                Signal("one.label", "one.text", LogicalValueType.String),
                Signal("one.flag", "one.mixed", LogicalValueType.Boolean),
                Signal("one.count", "one.mixed", LogicalValueType.Int32),
            ]);

        var selection = Selection.SelectStreams(catalog, maxEntities: 2);

        Assert.Equal("one.mixed", selection.Report.Id);
        Assert.Equal("one.source", selection.Report.ProviderId);
        Assert.Equal(["one.flag", "one.count"], selection.Signals.Select(signal => signal.Id));
        Assert.Equal(["first", "second"], selection.EntityIds);
        Assert.Equal(4, selection.SignalStreams.Count);
        Assert.Equal(2, selection.ReportStreams.Count);
    }

    [Fact]
    public void Source_level_reports_select_one_stream_without_an_entity()
    {
        var catalog = Catalog([Report("one.status", entityScoped: false)], [Signal("one.depth", "one.status", LogicalValueType.Float64)]);

        var selection = Selection.SelectStreams(catalog, maxEntities: 2);

        Assert.Null(Assert.Single(selection.EntityIds));
        Assert.Null(Assert.Single(selection.ReportStreams).EntityId);
    }

    [Fact]
    public void A_catalog_without_a_numeric_signal_is_an_error()
    {
        var catalog = Catalog([Report("one.text")], [Signal("one.label", "one.text", LogicalValueType.String)]);

        Assert.Throws<InvalidOperationException>(() => Selection.SelectStreams(catalog, maxEntities: 2));
    }

    [Fact]
    public void Selects_an_operation_by_capability_with_an_allowed_target()
    {
        var catalog = Catalog([], []);
        OperationDescriptor[] operations =
        [
            Operation("one.other", "other", OperationTargetRequirement.None),
            Operation("one.sample", "wanted", OperationTargetRequirement.Required, "kind-b"),
        ];

        var (operation, entityId) = Selection.SelectOperation(catalog, operations, "one.source", "wanted");

        Assert.Equal("one.sample", operation.Id);
        Assert.Equal("second", entityId);
    }

    [Theory]
    [InlineData(OperationTargetRequirement.None)]
    [InlineData(OperationTargetRequirement.Optional)]
    public void Operations_that_need_no_target_get_none(OperationTargetRequirement requirement)
    {
        var (_, entityId) = Selection.SelectOperation(
            Catalog([], []), [Operation("one.run", "wanted", requirement)], "one.source", "wanted");

        Assert.Null(entityId);
    }

    [Fact]
    public void A_missing_capability_is_an_error()
    {
        var error = Assert.Throws<InvalidOperationException>(
            () => Selection.SelectOperation(Catalog([], []), [], "one.source", "wanted"));

        Assert.Contains("wanted", error.Message, StringComparison.Ordinal);
    }

    private static CatalogManifest Catalog(ReportDescriptor[] reports, SignalDescriptor[] signals) => new(
        "1.0",
        "r1",
        "adapter",
        [new SourceDescriptor("one.source", "One", "r1", [])],
        [
            new EntityDescriptor("one.source", "first", "First", "kind-a"),
            new EntityDescriptor("one.source", "second", "Second", "kind-b"),
            new EntityDescriptor("one.source", "third", "Third", "kind-b"),
        ],
        reports,
        signals,
        Schemas: null);

    private static ReportDescriptor Report(string id, bool entityScoped = true) =>
        new("one.source", id, id, id, 1, entityScoped, null, [], []);

    private static SignalDescriptor Signal(string id, string reportId, LogicalValueType type) =>
        new("one.source", id, reportId, "/v", type, id, null, null, null, null, null, null, [], []);

    private static OperationDescriptor Operation(
        string id, string capability, OperationTargetRequirement requirement, params string[] entityTypes) => new(
        "one.source",
        id,
        1,
        id,
        "test",
        [capability],
        new OperationSchemaReference("in", 1),
        new OperationSchemaReference("out", 1),
        new OperationTargetPolicy(requirement, entityTypes),
        new OperationTimeout(100, 1000, 2000),
        false,
        false);
}
