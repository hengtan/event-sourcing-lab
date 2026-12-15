using System.Text;
using Lab.Gateway.Strangler;

namespace Lab.Gateway.Tests;

public sealed class ParityComparerTests
{
    private static readonly HashSet<string> None = [];

    private static ParityReport Compare(string a, string b, int statusA = 200, int statusB = 200, IReadOnlySet<string>? ignore = null) =>
        ParityComparer.Compare(statusA, Encoding.UTF8.GetBytes(a), statusB, Encoding.UTF8.GetBytes(b), ignore ?? None);

    [Fact]
    public void Property_order_does_not_matter_and_numbers_compare_by_value()
    {
        Compare("""{"a":"1","b":[1,2],"n":1.0}""", """{"n":1,"b":[1,2],"a":"1"}""").Match.ShouldBeTrue();
    }

    [Fact]
    public void A_different_value_is_reported_by_path_without_the_value()
    {
        var report = Compare("""{"balance":"1500.00","entries":[{"amount":"-10.00"}]}""", """{"balance":"1490.00","entries":[{"amount":"-10.01"}]}""");
        report.Differences.ShouldBe(["$.balance", "$.entries[0].amount"]);
        string.Join(" ", report.Differences).ShouldNotContain("1500");
    }

    [Fact]
    public void Missing_properties_array_length_and_type_changes_are_reported()
    {
        Compare("""{"a":1,"list":[1,2]}""", """{"list":[1],"extra":true}""").Differences.ShouldBe(["$.a", "$.extra", "$.list.length"]);
        Compare("""{"a":"1"}""", """{"a":1}""").Differences.ShouldBe(["$.a"]);
    }

    [Fact]
    public void Array_order_matters()
    {
        Compare("""[{"id":"1"},{"id":"2"}]""", """[{"id":"2"},{"id":"1"}]""").Differences.ShouldBe(["$[0].id", "$[1].id"]);
    }

    [Fact]
    public void A_status_difference_is_a_mismatch_even_with_the_same_body()
    {
        Compare("""{"code":"x"}""", """{"code":"x"}""", 404, 200).Differences.ShouldBe(["status"]);
    }

    [Fact]
    public void Ignored_fields_are_skipped_anywhere_in_the_document()
    {
        Compare("""{"generatedAt":"a","inner":{"generatedAt":"b","v":1}}""", """{"generatedAt":"c","inner":{"generatedAt":"d","v":1}}""",
            ignore: new HashSet<string> { "generatedAt" }).Match.ShouldBeTrue();
    }

    [Fact]
    public void Non_json_bodies_compare_byte_for_byte()
    {
        Compare("plain", "plain").Match.ShouldBeTrue();
        Compare("plain", "Plain").Differences.ShouldBe(["body"]);
        Compare("", "").Match.ShouldBeTrue();
    }

    [Fact]
    public void The_report_stops_after_a_bounded_number_of_differences()
    {
        var a = "[" + string.Join(",", Enumerable.Range(0, 50)) + "]";
        var b = "[" + string.Join(",", Enumerable.Range(100, 50)) + "]";
        Compare(a, b).Differences.Count.ShouldBe(ParityComparer.MaxDifferences);
    }
}
