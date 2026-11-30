using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SimInventory.Api.Data;
using SimInventory.Api.Integration;
using SimInventory.Api.Models;
using SimInventory.Api.Security;

namespace SimInventory.Api.Endpoints;

/// <summary>
/// Bulk SIM registration from an operator delivery list (CSV). The whole file is validated first and
/// imported in one transaction, so a batch is never half-registered. Every SIM still gets its own
/// sim_registered audit event, tagged with the batch, exactly like a single registration.
/// </summary>
public static class SimImportEndpoints
{
    public const int MaxRows = 2000;
    private static readonly string[] Required = ["phone_number", "iccid", "operator", "plan_type", "monthly_cost", "cost_centre"];

    public sealed record ParsedSim(int Row, Sim Sim);

    /// <summary>Validates every row. Returns the SIMs to insert or the list of problems (never both).</summary>
    public static (List<ParsedSim> Sims, List<string> Errors) Validate(SimpleCsv.Table table,
        ISet<string> existingPhones, ISet<string> existingIccids)
    {
        var errors = new List<string>();
        var sims = new List<ParsedSim>();
        var missing = Required.Where(h => !table.Headers.Contains(h)).ToArray();
        if (missing.Length > 0)
        {
            errors.Add("Missing columns: " + string.Join(", ", missing) +
                ". Required: phone_number, iccid, operator, plan_type, monthly_cost, cost_centre. Optional: contract_start, contract_end (YYYY-MM-DD).");
            return (sims, errors);
        }
        if (table.Rows.Count == 0) { errors.Add("The file contains no SIM rows."); return (sims, errors); }
        if (table.Rows.Count > MaxRows) { errors.Add($"The file has {table.Rows.Count} rows; import at most {MaxRows} at a time."); return (sims, errors); }

        var phonesInFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var iccidsInFile = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < table.Rows.Count; i++)
        {
            var r = table.Rows[i];
            var label = $"Row {i + 2}";
            string Get(string key) => r.TryGetValue(key, out var v) ? v.Trim() : string.Empty;
            var phone = Get("phone_number");
            var iccid = Get("iccid");
            var op = Get("operator");
            var plan = Get("plan_type");
            var centre = Get("cost_centre");
            var rowErrors = new List<string>();

            if (phone.Length == 0) rowErrors.Add("phone_number is required");
            if (iccid.Length == 0) rowErrors.Add("iccid is required");
            if (op.Length == 0) rowErrors.Add("operator is required");
            if (plan.Length == 0) rowErrors.Add("plan_type is required");
            if (centre.Length == 0) rowErrors.Add("cost_centre is required");
            if (!decimal.TryParse(Get("monthly_cost"), NumberStyles.Number, CultureInfo.InvariantCulture, out var cost) || cost < 0 || cost > 10_000_000m)
                rowErrors.Add("monthly_cost must be a non-negative number");
            DateOnly? start = null, end = null;
            if (Get("contract_start").Length > 0)
            {
                if (DateOnly.TryParseExact(Get("contract_start"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var s)) start = s;
                else rowErrors.Add("contract_start must be YYYY-MM-DD");
            }
            if (Get("contract_end").Length > 0)
            {
                if (DateOnly.TryParseExact(Get("contract_end"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var e)) end = e;
                else rowErrors.Add("contract_end must be YYYY-MM-DD");
            }
            if (start is { } cs && end is { } ce && ce < cs) rowErrors.Add("contract_end is before contract_start");

            if (phone.Length > 0)
            {
                if (existingPhones.Contains(phone)) rowErrors.Add($"phone number {phone} is already registered");
                else if (!phonesInFile.Add(phone)) rowErrors.Add($"phone number {phone} appears more than once in this file");
            }
            if (iccid.Length > 0)
            {
                if (existingIccids.Contains(iccid)) rowErrors.Add($"ICCID {iccid} is already registered");
                else if (!iccidsInFile.Add(iccid)) rowErrors.Add($"ICCID {iccid} appears more than once in this file");
            }

            if (rowErrors.Count > 0) { errors.Add($"{label}: {string.Join("; ", rowErrors)}."); continue; }
            sims.Add(new ParsedSim(i + 2, new Sim
            {
                PhoneNumber = phone, Iccid = iccid, Operator = op, PlanType = plan, MonthlyCost = Math.Round(cost, 2),
                ContractStart = start, ContractEnd = end, CostCentre = centre, Status = SimStatus.Available
            }));
        }
        if (errors.Count > 0) sims.Clear();
        return (sims, errors);
    }

    public static void MapSimImportEndpoints(this WebApplication app)
    {
        app.MapPost("/api/admin/sims/import", async (HttpRequest request, ClaimsPrincipal principal,
            SimInventoryDbContext db, CancellationToken ct) =>
        {
            var csv = await DirectoryEndpoints.ReadBodyAsync(request, ct);
            if (csv is null) return Results.BadRequest(new { message = "Send the SIM list as CSV text up to 2 MB." });
            SimpleCsv.Table table;
            try { table = SimpleCsv.Parse(csv); }
            catch (FormatException ex) { return Results.BadRequest(new { message = ex.Message }); }

            var existing = await db.Sims.AsNoTracking().Select(x => new { x.PhoneNumber, x.Iccid }).ToListAsync(ct);
            var phones = existing.Select(x => x.PhoneNumber).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var iccids = existing.Select(x => x.Iccid).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var (parsed, errors) = Validate(table, phones, iccids);
            if (errors.Count > 0)
                return Results.BadRequest(new { message = "Nothing was registered. Fix these rows and import the whole file again.", errors = errors.Take(100) });

            var batch = Guid.NewGuid();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            db.Sims.AddRange(parsed.Select(p => p.Sim));
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                // Another registration of one of these identities committed between validation and save.
                return Results.Conflict(new { message = "Nothing was registered: a SIM in this file was registered by someone else meanwhile. Import the file again to see which." });
            }
            foreach (var p in parsed)
            {
                await AuditWriter.WriteAsync(db, principal, "sim_registered", "sim", p.Sim.Id.ToString(),
                    JsonSerializer.Serialize(new { p.Sim.Operator, p.Sim.PlanType, p.Sim.CostCentre, source = "bulk_import", batch }));
            }
            await transaction.CommitAsync(ct);
            return Results.Ok(new { registered = parsed.Count, batch });
        }).RequireAuthorization("Administrators");
    }
}
