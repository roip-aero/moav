using System.Text.Json;
using Moav.Application.Catalog;
using Moav.Client.Internal;

namespace Moav.Client.Tests;

/// <summary>Strict validation of the gateway's closed keyword set; anything it cannot evaluate fails closed.</summary>
public sealed class SchemaValidatorTests
{
    [Theory]
    [InlineData("""{"type":"integer"}""", "1.0", true)]
    [InlineData("""{"type":"integer"}""", "1.5", false)]
    [InlineData("""{"type":["string","null"]}""", "null", true)]
    [InlineData("""{"enum":["a",1]}""", "1", true)]
    [InlineData("""{"const":{"a":1}}""", """{"a":2}""", false)]
    [InlineData("""{"minimum":1,"exclusiveMaximum":2}""", "2", false)]
    [InlineData("""{"multipleOf":0.1}""", "0.3", true)]
    [InlineData("""{"maxLength":1}""", "\"😀\"", true)]
    [InlineData("""{"pattern":"^[0-9]+$"}""", "\"12\\n\"", false)]
    [InlineData("""{"pattern":"^a[$]$"}""", "\"a$\"", true)]
    [InlineData("""{"required":["a"]}""", "{}", false)]
    [InlineData("""{"properties":{"a":true},"additionalProperties":false}""", """{"a":1,"b":2}""", false)]
    [InlineData("""{"patternProperties":{"^x":{"type":"number"}},"additionalProperties":false}""", """{"x1":1}""", true)]
    [InlineData("""{"propertyNames":{"maxLength":1}}""", """{"ab":1}""", false)]
    [InlineData("""{"dependentRequired":{"a":["b"]}}""", """{"a":1}""", false)]
    [InlineData("""{"prefixItems":[{"type":"string"}],"items":{"type":"number"}}""", """["a",1]""", true)]
    [InlineData("""{"items":{"type":"number"}}""", """[1,"a"]""", false)]
    [InlineData("""{"contains":{"const":1},"maxContains":1}""", "[1,1]", false)]
    [InlineData("""{"uniqueItems":true}""", """[{"a":1},{"a":1}]""", false)]
    [InlineData("""{"oneOf":[{"type":"number"},{"minimum":0}]}""", "1", false)]
    [InlineData("""{"not":{"type":"string"}}""", "1", true)]
    [InlineData("""{"if":{"type":"number"},"then":{"minimum":0},"else":{"type":"string"}}""", "-1", false)]
    [InlineData("""{"$ref":"#/$defs/n","$defs":{"n":{"type":"number"}}}""", "\"1\"", false)]
    public void Instances_are_judged_by_the_schema(string schema, string instance, bool valid)
    {
        Assert.Equal(valid, Validate(schema, instance) is null);
    }

    [Theory]
    [InlineData("""{"unevaluatedProperties":false}""")]
    [InlineData("""{"$schema":"http://json-schema.org/draft-07/schema#"}""")]
    [InlineData("""{"$ref":"https://example.test/schema"}""")]
    [InlineData("""{"$ref":"#/$defs/missing"}""")]
    [InlineData("""{"pattern":"("}""")]
    public void What_cannot_be_evaluated_is_a_compatibility_failure(string schema)
    {
        Assert.Throws<MoavCompatibilityException>(() => Validate(schema, "\"x\""));
    }

    [Theory]
    [InlineData("""{"$ref":"#"}""", "1")]
    [InlineData("""{"pattern":"^(a+)+$"}""", "\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa!\"")]
    public void Evaluation_is_bounded(string schema, string instance)
    {
        Assert.Throws<MoavResourceException>(() => Validate(schema, instance));
    }

    [Fact]
    public void Shared_formats_match_the_gateway()
    {
        var fixture = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "validation-parity.json"));
        foreach (var row in JsonSerializer.Deserialize<JsonElement>(fixture).GetProperty("formats").EnumerateArray())
        {
            var format = row[0].GetString();
            var schema = $$"""{"format":"{{format}}"}""";
            var gateway = ReportSchema.TryPrepare("format-" + format, 1, JsonSerializer.Deserialize<JsonElement>(schema), 32, []);
            Assert.NotNull(gateway);
            foreach (var index in new[] { 1, 2 })
            {
                Assert.Equal(index == 1, gateway.Validate(row[index]) is null);
                Assert.Equal(index == 1, Validate(schema, row[index].GetRawText()) is null);
            }
        }
    }

    // The gateway asserts 'format', so strict validation must reach the same verdict on the same value.
    [Theory]
    [InlineData("date-time", "\"2026-01-01T10:00:00Z\"", "\"2026-01-01T10:00:00.1234567+02:30\"", "\"2026-01-01t10:00:00z\"",
        "\"2026-02-29T00:00:00Z\"", "\"2026-01-01 10:00:00Z\"", "\"2026-01-01T24:00:00Z\"", "\"2026-01-01T10:00:00\"",
        "\"2026-01-01T12:00:60Z\"",
"\"2026-01-01T10:00:00+24:00\"", "\"2026-01-01T10:00:00.Z\"", "\"2026-01-01T10:00:00Z\\n\"", "1")]
    [InlineData("date", "\"2024-02-29\"", "\"2026-02-29\"", "\"2026-1-01\"", "\"2026-13-01\"", "\"0000-01-01\"", "\"2026-01-01Z\"", "\"0000-02-29\"", "\"0001-02-29\"", "null")]
    [InlineData("time", "\"10:00:00Z\"", "\"10:00:00.5-01:00\"", "\"10:00:00\"", "\"25:00:00Z\"", "\"10:60:00Z\"", "\"23:59:60Z\"",
        "\"10:00:60Z\"", "\"23:59:60+01:00\"", "\"00:59:60+01:00\"", "\"15:59:60-08:00\"", "\"23:59:61Z\"")]
    [InlineData("uuid", "\"0f8fad5b-d9cb-469f-a165-70867728950e\"", "\"0F8FAD5B-D9CB-469F-A165-70867728950E\"",
        "\"0f8fad5bd9cb469fa16570867728950e\"", "\"{0f8fad5b-d9cb-469f-a165-70867728950e}\"", "\" 0f8fad5b-d9cb-469f-a165-70867728950e\"")]
    [InlineData("ipv4", "\"192.0.2.1\"", "\"0.0.0.0\"", "\"192.0.2.256\"", "\"192.0.2\"", "\"192.0.02.1\"", "\"192.0.2.1 \"", "\"a.b.c.d\"")]
    [InlineData("byte", "0", "255", "256", "-1", "1.0", "1.5", "\"x\"")]
    [InlineData("sbyte", "-128", "127", "128", "-129")]
    [InlineData("int16", "32767", "32768", "-32769")]
    [InlineData("uint16", "65535", "65536", "-1")]
    [InlineData("int32", "1e2", "2147483647", "2147483648", "-2147483649")]
    [InlineData("uint32", "4294967295", "4294967296")]
    [InlineData("int64", "9223372036854775807", "9223372036854775808", "-9223372036854775809", "1e400")]
    [InlineData("uint64", "18446744073709551615", "18446744073709551616", "-1")]
    [InlineData("int128", "170141183460469231731687303715884105727", "170141183460469231731687303715884105728")]
    [InlineData("uint128", "340282366920938463463374607431768211455", "340282366920938463463374607431768211456")]
    [InlineData("decimal", "1.5", "79228162514264337593543950335", "1e400", "\"x\"")]
    [InlineData("custom", "\"x\"", "1.5")]
    public void Formats_are_asserted_as_the_gateway_asserts_them(string format, params string[] instances)
    {
        var schema = $$"""{"format":"{{format}}"}""";
        var gateway = ReportSchema.TryPrepare("format-" + format, 1, JsonSerializer.Deserialize<JsonElement>(schema), 32, []);
        Assert.NotNull(gateway);

        var differences = instances
            .Select(instance => (instance, expected: gateway.Validate(JsonSerializer.Deserialize<JsonElement>(instance)) is null))
            .Where(item => Validate(schema, item.instance) is null != item.expected)
            .Select(item => $"{item.instance} (gateway valid: {item.expected})");

        Assert.Empty(differences);
    }

    [Theory]
    [InlineData("duration")]
    [InlineData("email")]
    [InlineData("idn-email")]
    [InlineData("hostname")]
    [InlineData("idn-hostname")]
    [InlineData("ipv6")]
    [InlineData("uri")]
    [InlineData("uri-reference")]
    [InlineData("iri")]
    [InlineData("iri-reference")]
    [InlineData("uri-template")]
    [InlineData("json-pointer")]
    [InlineData("relative-json-pointer")]
    [InlineData("regex")]
    public void A_string_format_the_client_cannot_assert_is_a_compatibility_failure(string format)
    {
        var schema = $$"""{"format":"{{format}}"}""";

        Assert.Throws<MoavCompatibilityException>(() => Validate(schema, "\"x\""));
        Assert.Null(Validate(schema, "1"));
    }

    [Fact]
    public void A_date_time_with_a_leap_second_is_a_compatibility_failure()
    {
        Assert.Throws<MoavCompatibilityException>(() => Validate("""{"format":"date-time"}""", "\"2016-12-31T23:59:60Z\""));
    }

    private static string? Validate(string schema, string instance)
    {
        using var rules = JsonDocument.Parse(schema);
        using var value = JsonDocument.Parse(instance);
        return SchemaValidator.Validate(rules.RootElement, value.RootElement);
    }
}
