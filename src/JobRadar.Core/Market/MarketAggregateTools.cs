using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using JobRadar.Core.Storage;
using Microsoft.Extensions.AI;

namespace JobRadar.Core.Market;

/// <summary>The market aggregates as AIFunction tools for the market-question workflow (#128, used by #129).</summary>
public static class MarketAggregateTools
{
    /// <summary>
    /// Builds the four aggregate tools over the given aggregates. The numbers come from the SQL queries, never
    /// from a model; each tool takes the shared <see cref="OfferSearchFilters"/> as JSON. A salary floor missing
    /// its currency or period is rejected at binding, naming the missing part, instead of defaulting to Hour.
    /// </summary>
    public static IReadOnlyList<AIFunction> CreateTools(MarketAggregates aggregates)
    {
        ArgumentNullException.ThrowIfNull(aggregates);
        var serializerOptions = new JsonSerializerOptions(AIJsonUtilities.DefaultOptions)
        {
            Converters = { new SalaryFloorJsonConverter() },
        };
        // The custom converter hides SalaryFloor's shape from schema generation; restore it on the filters node
        // so the workflow's model still sees amount, currency and period as required parts of a floor.
        var schemaOptions = new AIJsonSchemaCreateOptions
        {
            TransformSchemaNode = (context, schema) =>
            {
                if (context.TypeInfo.Type == typeof(OfferSearchFilters)
                    && schema is JsonObject filtersObject
                    && filtersObject["properties"] is JsonObject properties)
                {
                    properties["salaryFloor"] = SalaryFloorSchema();
                }

                return schema;
            },
        };
        return
        [
            AIFunctionFactory.Create(
                (OfferSearchFilters filters, CancellationToken cancellationToken) =>
                    aggregates.CountOffersAsync(filters, cancellationToken),
                ToolOptions("count_offers", "Count the archived offers (canonical, successfully extracted) that match the filters. Returns the count and the sample size.", serializerOptions, schemaOptions)),
            AIFunctionFactory.Create(
                (OfferSearchFilters filters, CancellationToken cancellationToken) =>
                    aggregates.SalaryPercentilesAsync(filters, cancellationToken),
                ToolOptions("salary_percentiles", "Salary p25, median (p50) and p75 per contract type, currency and pay period, without conversion. Offers without a qualifying salary are excluded; each group carries its sample size.", serializerOptions, schemaOptions)),
            AIFunctionFactory.Create(
                (OfferSearchFilters filters, int limit = 10, CancellationToken cancellationToken = default) =>
                    aggregates.TopSkillsAsync(filters, limit, cancellationToken),
                ToolOptions("top_skills", "The most common skills of the matching offers, counted once per offer across required and nice-to-have skills. limit defaults to 10 and is clamped to 1..50; the result carries the matched offer count.", serializerOptions, schemaOptions)),
            AIFunctionFactory.Create(
                (string skill, OfferSearchFilters filters, CancellationToken cancellationToken) =>
                    aggregates.SkillTrendAsync(skill, filters, cancellationToken),
                ToolOptions("skill_trend", "Offers listing the given skill per calendar month, with each month's sample size, the empty months in range and the number of undated offers excluded.", serializerOptions, schemaOptions)),
        ];
    }

    private static AIFunctionFactoryOptions ToolOptions(string name, string description, JsonSerializerOptions serializerOptions, AIJsonSchemaCreateOptions schemaOptions) => new()
    {
        Name = name,
        Description = description,
        SerializerOptions = serializerOptions,
        JsonSchemaCreateOptions = schemaOptions,
    };

    private static JsonObject SalaryFloorSchema() => new()
    {
        ["type"] = "object",
        ["description"] = "A minimum salary; amount, currency and period are all required and an omitted part is rejected.",
        ["properties"] = new JsonObject
        {
            ["amount"] = new JsonObject { ["type"] = "number", ["description"] = "The minimum amount, at least 0." },
            ["currency"] = new JsonObject { ["type"] = "string", ["description"] = "The three-letter currency code, like PLN." },
            ["period"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("Hour", "Day", "Month", "Year") },
        },
        ["required"] = new JsonArray("amount", "currency", "period"),
    };
}

/// <summary>
/// Binds a <see cref="SalaryFloor"/> from JSON only when its amount, currency and period are all present: the
/// non-nullable <see cref="SalaryPeriod"/> would otherwise bind an omitted period as the default Hour (#128 AC6).
/// A missing part throws an ArgumentException naming it; the typed constructor keeps the same rule for direct calls.
/// </summary>
internal sealed class SalaryFloorJsonConverter : JsonConverter<SalaryFloor>
{
    public override SalaryFloor Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartObject)
        {
            throw new JsonException("The salary floor must be a JSON object with amount, currency and period.");
        }

        decimal? amount = null;
        string? currency = null;
        SalaryPeriod? period = null;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new JsonException("The salary floor must be a JSON object with amount, currency and period.");
            }

            var name = reader.GetString();
            if (!reader.Read())
            {
                throw new JsonException("The salary floor must be a JSON object with amount, currency and period.");
            }
            if (string.Equals(name, "amount", StringComparison.OrdinalIgnoreCase))
            {
                amount = reader.GetDecimal();
            }
            else if (string.Equals(name, "currency", StringComparison.OrdinalIgnoreCase))
            {
                currency = reader.GetString();
            }
            else if (string.Equals(name, "period", StringComparison.OrdinalIgnoreCase))
            {
                period = ReadPeriod(ref reader);
            }
            else
            {
                reader.Skip();
            }
        }

        if (amount is null)
        {
            throw new ArgumentException("The salary floor is missing its amount.");
        }

        if (string.IsNullOrWhiteSpace(currency))
        {
            throw new ArgumentException("The salary floor is missing its currency.");
        }

        if (period is null)
        {
            throw new ArgumentException("The salary floor is missing its period.");
        }

        return new SalaryFloor(amount.Value, currency, period.Value);
    }

    public override void Write(Utf8JsonWriter writer, SalaryFloor value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(value);
        writer.WriteStartObject();
        writer.WriteNumber("amount", value.Amount);
        writer.WriteString("currency", value.Currency);
        writer.WriteString("period", value.Period.ToString());
        writer.WriteEndObject();
    }

    private static SalaryPeriod ReadPeriod(ref Utf8JsonReader reader)
    {
        if (reader.TokenType == JsonTokenType.String
            && Enum.TryParse(reader.GetString(), ignoreCase: true, out SalaryPeriod parsed))
        {
            return parsed;
        }

        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var number) && Enum.IsDefined(typeof(SalaryPeriod), number))
        {
            return (SalaryPeriod)number;
        }

        throw new ArgumentException("The salary floor has an invalid period; use Hour, Day, Month or Year.");
    }
}
