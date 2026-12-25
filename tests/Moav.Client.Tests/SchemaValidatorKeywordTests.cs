using System.Text.Json;
using Moav.Client.Internal;

namespace Moav.Client.Tests;

/// <summary>
/// Each keyword against an instance that satisfies it, one that violates it and one of a type it does not constrain.
/// </summary>
public sealed class SchemaValidatorKeywordTests
{
    [Theory]
    [InlineData("true", "1", true)]
    [InlineData("false", "1", false)]
    [InlineData("""{"$id":"x","$comment":"c","title":"t","description":"d","default":1,"examples":[1],"deprecated":true,"readOnly":true,"writeOnly":true}""", "1", true)]
    [InlineData("""{"then":false,"else":false,"minContains":2,"maxContains":0}""", "[1]", true)]
    [InlineData("""{"$schema":"https://json-schema.org/draft/2020-12/schema","type":"number"}""", "1", true)]
    [InlineData("""{"type":"null"}""", "0", false)]
    [InlineData("""{"type":"boolean"}""", "false", true)]
    [InlineData("""{"type":"boolean"}""", "true", true)]
    [InlineData("""{"type":"boolean"}""", "1", false)]
    [InlineData("""{"type":"object"}""", "{}", true)]
    [InlineData("""{"type":"object"}""", "[]", false)]
    [InlineData("""{"type":"array"}""", "[]", true)]
    [InlineData("""{"type":"array"}""", "{}", false)]
    [InlineData("""{"type":"string"}""", "1", false)]
    [InlineData("""{"type":"number"}""", "\"1\"", false)]
    [InlineData("""{"type":"integer"}""", "\"1\"", false)]
    [InlineData("""{"type":"integer"}""", "1e40", true)]
    [InlineData("""{"enum":["a","b"]}""", "\"c\"", false)]
    [InlineData("""{"const":1}""", "1", true)]
    [InlineData("""{"multipleOf":2}""", "\"x\"", true)]
    [InlineData("""{"multipleOf":2}""", "3", false)]
    [InlineData("""{"multipleOf":1e300}""", "1e400", false)]
    [InlineData("""{"multipleOf":2}""", "1e40", true)]
    [InlineData("""{"multipleOf":0}""", "1", false)]
    [InlineData("""{"maximum":2}""", "\"x\"", true)]
    [InlineData("""{"maximum":2}""", "2", true)]
    [InlineData("""{"maximum":2}""", "3", false)]
    [InlineData("""{"maximum":2}""", "1e400", false)]
    [InlineData("""{"maximum":1e400}""", "2", true)]
    [InlineData("""{"exclusiveMaximum":2}""", "\"x\"", true)]
    [InlineData("""{"exclusiveMaximum":2}""", "1", true)]
    [InlineData("""{"minimum":2}""", "\"x\"", true)]
    [InlineData("""{"minimum":2}""", "2", true)]
    [InlineData("""{"minimum":2}""", "1", false)]
    [InlineData("""{"exclusiveMinimum":2}""", "\"x\"", true)]
    [InlineData("""{"exclusiveMinimum":2}""", "3", true)]
    [InlineData("""{"exclusiveMinimum":2}""", "2", false)]
    [InlineData("""{"maxLength":2}""", "1", true)]
    [InlineData("""{"maxLength":2}""", "\"abc\"", false)]
    [InlineData("""{"maxLength":1e20}""", "\"abc\"", true)]
    [InlineData("""{"minLength":2}""", "1", true)]
    [InlineData("""{"minLength":2}""", "\"ab\"", true)]
    [InlineData("""{"minLength":2}""", "\"a\"", false)]
    [InlineData("""{"pattern":"a"}""", "1", true)]
    [InlineData("""{"pattern":"^\\$[0-9]$"}""", "\"$1\"", true)]
    [InlineData("""{"maxItems":1}""", "1", true)]
    [InlineData("""{"maxItems":1}""", "[1]", true)]
    [InlineData("""{"maxItems":1}""", "[1,2]", false)]
    [InlineData("""{"minItems":1}""", "1", true)]
    [InlineData("""{"minItems":1}""", "[1]", true)]
    [InlineData("""{"minItems":1}""", "[]", false)]
    [InlineData("""{"uniqueItems":true}""", "1", true)]
    [InlineData("""{"uniqueItems":true}""", "[1,2]", true)]
    [InlineData("""{"uniqueItems":false}""", "[1,1]", true)]
    [InlineData("""{"prefixItems":[{"type":"string"}]}""", "1", true)]
    [InlineData("""{"prefixItems":[{"type":"string"}]}""", "[1]", false)]
    [InlineData("""{"items":false}""", "1", true)]
    [InlineData("""{"items":false}""", "[]", true)]
    [InlineData("""{"contains":{"const":1}}""", "1", true)]
    [InlineData("""{"contains":{"const":1}}""", "[2]", false)]
    [InlineData("""{"contains":{"const":1},"minContains":2}""", "[1,1]", true)]
    [InlineData("""{"contains":{"const":1},"minContains":2}""", "[1]", false)]
    [InlineData("""{"maxProperties":1}""", "1", true)]
    [InlineData("""{"maxProperties":1}""", """{"a":1}""", true)]
    [InlineData("""{"maxProperties":1}""", """{"a":1,"b":1}""", false)]
    [InlineData("""{"minProperties":1}""", "1", true)]
    [InlineData("""{"minProperties":1}""", """{"a":1}""", true)]
    [InlineData("""{"minProperties":1}""", "{}", false)]
    [InlineData("""{"required":["a"]}""", "1", true)]
    [InlineData("""{"required":["a"]}""", """{"a":null}""", true)]
    [InlineData("""{"dependentRequired":{"a":["b"]}}""", "1", true)]
    [InlineData("""{"dependentRequired":{"a":["b"]}}""", """{"c":1}""", true)]
    [InlineData("""{"dependentRequired":{"a":["b"]}}""", """{"a":1,"b":2}""", true)]
    [InlineData("""{"properties":{"a":false}}""", "1", true)]
    [InlineData("""{"properties":{"a":false}}""", """{"b":1}""", true)]
    [InlineData("""{"properties":{"a":false}}""", """{"a":1}""", false)]
    [InlineData("""{"patternProperties":{"^a":false}}""", "1", true)]
    [InlineData("""{"patternProperties":{"^a":false}}""", """{"b":1}""", true)]
    [InlineData("""{"patternProperties":{"^a":false}}""", """{"a1":1}""", false)]
    [InlineData("""{"additionalProperties":false}""", "1", true)]
    [InlineData("""{"additionalProperties":false}""", "{}", true)]
    [InlineData("""{"additionalProperties":false}""", """{"a":1}""", false)]
    [InlineData("""{"additionalProperties":{"type":"number"}}""", """{"a":1}""", true)]
    [InlineData("""{"propertyNames":false}""", "1", true)]
    [InlineData("""{"propertyNames":{"maxLength":1}}""", """{"a":1}""", true)]
    [InlineData("""{"allOf":[true,{"type":"number"}]}""", "1", true)]
    [InlineData("""{"allOf":[true,false]}""", "1", false)]
    [InlineData("""{"anyOf":[false,{"type":"number"}]}""", "1", true)]
    [InlineData("""{"anyOf":[false,false]}""", "1", false)]
    [InlineData("""{"oneOf":[false,true]}""", "1", true)]
    [InlineData("""{"not":true}""", "1", false)]
    [InlineData("""{"if":{"type":"number"},"then":{"minimum":0}}""", "1", true)]
    [InlineData("""{"if":{"type":"number"},"then":{"minimum":0}}""", "\"x\"", true)]
    [InlineData("""{"if":{"type":"number"},"else":{"type":"string"}}""", "-1", true)]
    [InlineData("""{"if":{"type":"number"},"else":{"type":"string"}}""", "true", false)]
    [InlineData("""{"$ref":"#/$defs/a%20b","$defs":{"a b":{"type":"number"}}}""", "1", true)]
    public void A_keyword_constrains_only_what_it_applies_to(string schema, string instance, bool valid)
    {
        Assert.Equal(valid, Validate(schema, instance) is null);
    }

    [Theory]
    [InlineData("""{"items":{"type":"number"}}""", """[1,"a"]""", "#/[]: violates 'type'")]
    [InlineData("""{"properties":{"a":{"minimum":1}}}""", """{"a":0}""", "#/a: violates 'minimum'")]
    [InlineData("false", "1", "#: no value is allowed")]
    public void A_violation_names_the_location_and_keyword(string schema, string instance, string expected)
    {
        Assert.Equal(expected, Validate(schema, instance));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("""{"type":"date"}""")]
    [InlineData("""{"type":["date"]}""")]
    [InlineData("""{"$schema":2020}""")]
    [InlineData("""{"$ref":null}""")]
    [InlineData("""{"$ref":"#anchor"}""")]
    public void A_malformed_schema_is_a_compatibility_failure(string schema)
    {
        Assert.Throws<MoavCompatibilityException>(() => Validate(schema, "1"));
    }

    [Fact]
    public void Quadratic_uniqueness_is_charged_against_the_evaluation_budget()
    {
        var items = "[" + string.Join(',', Enumerable.Range(0, 2000)) + "]";

        Assert.Throws<MoavResourceException>(() => Validate("""{"uniqueItems":true}""", items));
    }

    private static string? Validate(string schema, string instance)
    {
        using var rules = JsonDocument.Parse(schema);
        using var value = JsonDocument.Parse(instance);
        return SchemaValidator.Validate(rules.RootElement, value.RootElement);
    }
}
