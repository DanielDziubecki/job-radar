using JobRadar.Core.Ingestion;
using JobRadar.Core.Storage;

namespace JobRadar.Worker.Tests.Ingestion;

/// <summary>The JSON round trip of <see cref="SourceCriteria"/> (#238 AC9).</summary>
public sealed class SourceCriteriaJsonTests
{
    [Fact]
    public void CriteriaOfEveryKindSurviveTheJsonRoundTrip()
    {
        var original = new SourceCriteria(
        [
            new SourceCriterion("c1", SourceCriterionKind.Contract, "B2B contract"),
            new SourceCriterion("c2", SourceCriterionKind.WorkMode, "Fully remote work"),
            new SourceCriterion("c3", SourceCriterionKind.SalaryFloor, "At least 100 PLN per hour", new SalaryFloor(100.5m, "PLN", SalaryPeriod.Hour)),
            new SourceCriterion("c4", SourceCriterionKind.Skill, ".NET as the main stack", boardField: new BoardField("categories", "net", coversFully: true)),
            new SourceCriterion("c5", SourceCriterionKind.Location, "Based in Warsaw", boardField: new BoardField("cities", "warszawa", coversFully: false)),
            new SourceCriterion("c6", SourceCriterionKind.Seniority, "Senior level"),
            new SourceCriterion("c7", SourceCriterionKind.Other, "A small product team"),
        ]);

        var read = SourceCriteria.FromJson(original.ToJson());

        Assert.Equal(original, read);
        var salary = Assert.IsType<SalaryFloor>(read.Criteria[2].Salary);
        Assert.Equal((100.5m, "PLN", SalaryPeriod.Hour), (salary.Amount, salary.Currency, salary.Period));
        Assert.Equal(new BoardField("categories", "net", true), read.Criteria[3].BoardField);
        Assert.False(read.Criteria[4].BoardField?.CoversFully);
        Assert.Equal(["c1", "c2", "c3", "c4", "c5", "c6", "c7"], read.Criteria.Select(c => c.Id));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("""{"criteria":[{"id":"c1","kind":"Contract","description":"B2B"}""")]
    public void MalformedJsonIsRejected(string json)
    {
        Assert.Throws<FormatException>(() => SourceCriteria.FromJson(json));
    }

    [Theory]
    [InlineData("""{"criteria":[{"id":"c1","kind":"Teleport","description":"B2B"}]}""")]
    [InlineData("""{"criteria":[{"id":"c1","kind":"Contract","description":" "}]}""")]
    [InlineData("""{"criteria":[{"id":"","kind":"Contract","description":"B2B"}]}""")]
    [InlineData("""{"criteria":[{"id":"c1","kind":"SalaryFloor","description":"Pay"}]}""")]
    [InlineData("""{"criteria":[{"id":"c1","kind":"SalaryFloor","description":"Pay","salary":{"amount":0,"currency":"PLN","period":"Hour"}}]}""")]
    [InlineData("""{"criteria":[{"id":"c1","kind":"SalaryFloor","description":"Pay","salary":{"amount":100,"currency":"zł","period":"Hour"}}]}""")]
    [InlineData("""{"criteria":[{"id":"c1","kind":"SalaryFloor","description":"Pay","salary":{"amount":100,"currency":"PLN","period":"Week"}}]}""")]
    [InlineData("""{"criteria":[{"id":"c1","kind":"Contract","description":"B2B","salary":{"amount":100,"currency":"PLN","period":"Hour"}}]}""")]
    [InlineData("""{"criteria":[{"id":"c1","kind":"Contract","description":"B2B"},{"id":"c1","kind":"Skill","description":"C#"}]}""")]
    [InlineData("""{"criteria":[{"id":"c1","kind":"Skill","description":"C#","boardField":{"name":"categories","value":" ","coversFully":true}}]}""")]
    [InlineData("""{"criteria":[{"id":"c1","kind":"Contract","description":"B2B","extra":1}]}""")]
    [InlineData("""{"criteria":null}""")]
    public void JsonThatBreaksADomainRuleIsRejected(string json)
    {
        Assert.Throws<FormatException>(() => SourceCriteria.FromJson(json));
    }

    // ---- #295: the criteria a judge receives, compared without board fields -------------------------

    [Fact]
    public void CriteriaThatDifferOnlyInBoardFieldsAreEqualOnceBoardFieldsAreRemoved()
    {
        var justJoinIt = new SourceCriteria(
        [
            new SourceCriterion("c1", SourceCriterionKind.Contract, "B2B contract", boardField: new BoardField("employmentType", "b2b", coversFully: true)),
            new SourceCriterion("c2", SourceCriterionKind.Skill, ".NET as the main stack", boardField: new BoardField("categories", "net", coversFully: false)),
            new SourceCriterion("c3", SourceCriterionKind.SalaryFloor, "At least 150 PLN per hour", new SalaryFloor(150m, "PLN", SalaryPeriod.Hour)),
        ]);
        var noFluffJobs = new SourceCriteria(
        [
            new SourceCriterion("c1", SourceCriterionKind.Contract, "B2B contract"),
            new SourceCriterion("c2", SourceCriterionKind.Skill, ".NET as the main stack", boardField: new BoardField("category", "backend", coversFully: true)),
            new SourceCriterion("c3", SourceCriterionKind.SalaryFloor, "At least 150 PLN per hour", new SalaryFloor(150m, "PLN", SalaryPeriod.Hour)),
        ]);

        Assert.NotEqual(justJoinIt, noFluffJobs);
        Assert.Equal(justJoinIt.WithoutBoardFields(), noFluffJobs.WithoutBoardFields());
        Assert.True(OfferSource.SameJson(justJoinIt.WithoutBoardFields().ToJson(), noFluffJobs.WithoutBoardFields().ToJson()));
        Assert.All(justJoinIt.WithoutBoardFields().Criteria, c => Assert.Null(c.BoardField));
    }

    private static SourceCriterion Contract(string id = "c1", SourceCriterionKind kind = SourceCriterionKind.Contract, string description = "B2B contract") =>
        new(id, kind, description, boardField: new BoardField("employmentType", "b2b", true));

    private static SourceCriterion Floor(decimal amount = 150m) =>
        new("c2", SourceCriterionKind.SalaryFloor, "At least 150 PLN per hour", new SalaryFloor(amount, "PLN", SalaryPeriod.Hour));

    public static TheoryData<string, SourceCriteria> ChangedCriteria => new()
    {
        { "description", new SourceCriteria([Contract(description: "B2B or contract of mandate"), Floor()]) },
        { "kind", new SourceCriteria([Contract(kind: SourceCriterionKind.Other), Floor()]) },
        { "id", new SourceCriteria([Contract(id: "c9"), Floor()]) },
        { "salary", new SourceCriteria([Contract(), Floor(200m)]) },
        { "extra criterion", new SourceCriteria([Contract(), Floor(), new SourceCriterion("c3", SourceCriterionKind.Skill, "Python")]) },
    };

    [Theory]
    [MemberData(nameof(ChangedCriteria))]
    public void CriteriaThatDifferInMoreThanBoardFieldsStayDifferentWithoutBoardFields(string changed, SourceCriteria other)
    {
        var original = new SourceCriteria([Contract(), Floor()]);

        Assert.False(OfferSource.SameJson(original.WithoutBoardFields().ToJson(), other.WithoutBoardFields().ToJson()), changed);
    }
}
