using SimInventory.Api.Endpoints;
using SimInventory.Api.Integration;
using SimInventory.Api.Models;
using Xunit;

namespace SimInventory.Api.Tests;

public class IntegrationUnitTests
{
    [Fact]
    public void CsvParserHandlesQuotesCommasAndHeaderCase()
    {
        var table = SimpleCsv.Parse("﻿Employee Number,Full_Name\r\nE1,\"Otieno, Brian \"\"BO\"\"\"\r\nE2,Wanjiru Kamau\r\n");
        Assert.Equal(["employee_number", "full_name"], table.Headers);
        Assert.Equal("Otieno, Brian \"BO\"", table.Rows[0]["full_name"]);
        Assert.Equal(2, table.Rows.Count);
    }

    [Theory]
    [InlineData("2026-10", true, 2026, 10)]
    [InlineData("2026-10-01", true, 2026, 10)]
    [InlineData("10/2026", false, 0, 0)]
    [InlineData("", false, 0, 0)]
    public void PeriodsParseToTheFirstOfTheMonth(string input, bool ok, int year, int month)
    {
        Assert.Equal(ok, CostIntelligenceEndpoints.TryParsePeriod(input, out var period));
        if (ok) Assert.Equal(new DateOnly(year, month, 1), period);
    }

    [Theory]
    [InlineData(1000, 1000, false)]
    [InlineData(1499, 1000, false)]
    [InlineData(1500, 1000, true)]
    [InlineData(500, 1000, true)]
    [InlineData(100, 0, false)]
    public void RuleFlagsBillsFarFromTheContract(decimal amount, decimal contracted, bool flagged) =>
        Assert.Equal(flagged, CostIntelligenceEndpoints.EvaluateRule(amount, contracted).Flagged);

    [Fact]
    public void WebhookSignatureRejectsTamperingAndReplay()
    {
        const string secret = "0123456789abcdef0123456789abcdef";
        var now = DateTimeOffset.UtcNow;
        var ts = now.ToUnixTimeSeconds().ToString();
        var signature = HrWebhookSignature.Sign(secret, ts, "{\"a\":1}");
        Assert.True(HrWebhookSignature.IsValid(secret, ts, signature, "{\"a\":1}", now));
        Assert.False(HrWebhookSignature.IsValid(secret, ts, signature, "{\"a\":2}", now));
        Assert.False(HrWebhookSignature.IsValid(secret, ts, signature, "{\"a\":1}", now.AddMinutes(10)));
        Assert.False(HrWebhookSignature.IsValid("another-secret-0123456789abcdefgh", ts, signature, "{\"a\":1}", now));
    }

    [Theory]
    [InlineData("Active", EmploymentStatus.Active)]
    [InlineData("on leave", EmploymentStatus.Inactive)]
    [InlineData("RESIGNED", EmploymentStatus.Terminated)]
    public void HrStatusesMapToEmploymentStatus(string value, EmploymentStatus expected)
    {
        Assert.True(EmployeeDirectorySync.TryParseStatus(value, out var status));
        Assert.Equal(expected, status);
    }

    [Fact]
    public void UnknownHrStatusIsRejectedRatherThanGuessed() =>
        Assert.False(EmployeeDirectorySync.TryParseStatus("maybe", out _));

    [Fact]
    public void MigrationScriptsAreEmbeddedInOrder()
    {
        var ids = Data.SchemaMigrator.LoadScripts().Select(s => s.Id).ToList();
        Assert.Equal(["0001_baseline", "0002_governance_billing_ml_hr", "0003_audit_append_only"], ids);
    }

    [Fact]
    public void BulkSimValidationReportsEveryProblemAndRegistersNothing()
    {
        var table = SimpleCsv.Parse(
            "phone_number,iccid,operator,plan_type,monthly_cost,contract_start,contract_end,cost_centre\n" +
            "P1,I1,Safaricom,Data bundle,1400,2026-01-01,2027-12-31,FIN-021\n" +
            "P1,I2,Airtel,Corporate voice,-5,,,OPS-014\n" +
            "P3,TAKEN,Telkom Kenya,Data bundle,900,2027-01-01,2026-01-01,\n");
        var (sims, errors) = SimImportEndpoints.Validate(table,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(["TAKEN"], StringComparer.OrdinalIgnoreCase));
        Assert.Empty(sims);
        Assert.Equal(2, errors.Count);
        Assert.Contains("appears more than once", errors[0]);
        Assert.Contains("monthly_cost", errors[0]);
        Assert.Contains("already registered", errors[1]);
        Assert.Contains("contract_end is before contract_start", errors[1]);
        Assert.Contains("cost_centre is required", errors[1]);
    }

    [Fact]
    public void BulkSimValidationAcceptsACleanFileAndRequiresTheColumns()
    {
        var ok = SimpleCsv.Parse("phone_number,iccid,operator,plan_type,monthly_cost,cost_centre\nP9,I9,Airtel,Corporate voice,900.50,OPS-014\n");
        var (sims, errors) = SimImportEndpoints.Validate(ok, new HashSet<string>(), new HashSet<string>());
        Assert.Empty(errors);
        Assert.Equal(900.50m, Assert.Single(sims).Sim.MonthlyCost);

        var missing = SimpleCsv.Parse("phone_number,iccid\nP1,I1\n");
        Assert.Contains("Missing columns", Assert.Single(SimImportEndpoints.Validate(missing, new HashSet<string>(), new HashSet<string>()).Errors));
    }
}
