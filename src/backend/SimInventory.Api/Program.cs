using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Google.Apis.Auth;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using SimInventory.Api.Data;
using SimInventory.Api.Models;
using SimInventory.Api.Intelligence;
using SimInventory.Api.Security;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using SimInventory.Api.Endpoints;
using SimInventory.Api.Integration;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

// Maintenance commands run the same code path as the API, then exit:
//   dotnet SimInventory.Api.dll migrate     apply pending versioned SQL migrations
//   dotnet SimInventory.Api.dll seed-demo   migrate, then add/refresh synthetic demonstration data
var cliCommand = args.FirstOrDefault(a => a is "migrate" or "seed-demo");

builder.Services.AddControllers();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddScoped<TokenService>();
builder.Services.AddHttpClient<HrDirectoryClient>(client => client.Timeout = TimeSpan.FromSeconds(60));

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("ConnectionStrings:DefaultConnection is not configured.");
builder.Services.AddDbContext<SimInventoryDbContext>(options => options.UseNpgsql(connectionString));

var signingKey = builder.Configuration["Authentication:JwtSigningKey"];
if (string.IsNullOrWhiteSpace(signingKey) && (builder.Environment.IsDevelopment() || cliCommand is not null))
    signingKey = "LOCAL-ONLY-DO-NOT-USE-IN-PRODUCTION-KEY-CHANGE-ME-123456789";
if (string.IsNullOrWhiteSpace(signingKey) || Encoding.UTF8.GetByteCount(signingKey) < 32)
    throw new InvalidOperationException("Configure Authentication:JwtSigningKey with a random value of at least 32 bytes.");

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
{
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidIssuer = builder.Configuration["Authentication:Issuer"] ?? "sim-inventory",
        ValidateAudience = true,
        ValidAudience = builder.Configuration["Authentication:Audience"] ?? "sim-inventory-client",
        ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingKey)),
        ValidateLifetime = true,
        ClockSkew = TimeSpan.FromSeconds(30),
        NameClaimType = ClaimTypes.Name,
        RoleClaimType = ClaimTypes.Role
    };
    options.Events = new JwtBearerEvents
    {
        OnTokenValidated = async context =>
        {
            var userIdText = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!Guid.TryParse(userIdText, out var userId))
            {
                context.Fail("Invalid account.");
                return;
            }

            var db = context.HttpContext.RequestServices.GetRequiredService<SimInventoryDbContext>();
            var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId);
            if (user is null || !user.IsActive)
            {
                context.Fail("This account is disabled or no longer exists.");
                return;
            }

            var identity = context.Principal?.Identity as ClaimsIdentity;
            if (identity is not null)
            {
                foreach (var roleClaim in identity.FindAll(ClaimTypes.Role).ToArray())
                    identity.RemoveClaim(roleClaim);
                identity.AddClaim(new Claim(ClaimTypes.Role, user.Role.ToString()));
            }
        }
    };
});
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddFixedWindowLimiter("auth", limiter =>
    {
        limiter.PermitLimit = 10;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
        limiter.AutoReplenishment = true;
    });
    options.AddFixedWindowLimiter("integration", limiter =>
    {
        limiter.PermitLimit = 60;
        limiter.Window = TimeSpan.FromMinutes(1);
        limiter.QueueLimit = 0;
        limiter.AutoReplenishment = true;
    });
});

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("Session", policy => policy.RequireAuthenticatedUser()
        .RequireClaim("stage", "session"));
    options.AddPolicy("Managers", policy => policy.RequireAuthenticatedUser()
        .RequireClaim("stage", "session")
        .RequireRole(nameof(UserRole.Administrator), nameof(UserRole.DepartmentalManager)));
    options.AddPolicy("Administrators", policy => policy.RequireAuthenticatedUser()
        .RequireClaim("stage", "session").RequireRole(nameof(UserRole.Administrator)));
});

var origins = (builder.Configuration["Cors:AllowedOrigins"] ?? "http://localhost:3000")
    .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
builder.Services.AddCors(options => options.AddPolicy("Frontend", policy =>
    policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod()));

var app = builder.Build();

// The hosting platform terminates public HTTPS; local development may use HTTP.
app.UseRouting();
app.UseCors("Frontend");
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

// Schema changes are reviewed, versioned SQL scripts (Data/Migrations), applied by the migrate
// command in the deploy workflow. Production startup does no schema work. For a fresh local
// database, Database:InitializeOnStartup (default on in Development) migrates and seeds demo data.
if (cliCommand is not null)
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<SimInventoryDbContext>();
    var log = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Maintenance");
    var applied = await SchemaMigrator.MigrateAsync(db, log);
    log.LogInformation("Migrations applied: {Count} ({List})", applied.Count, string.Join(", ", applied));
    if (cliCommand == "seed-demo")
    {
        var summary = await DemoDataSeeder.SeedAsync(db, includeBilling: true, DateOnly.FromDateTime(DateTime.UtcNow));
        log.LogInformation("Demo data: {Created} employees created, {Renamed} renamed, {Sims} SIMs, {Costs} cost records",
            summary.EmployeesCreated, summary.EmployeesRenamed, summary.SimsCreated, summary.CostRecordsCreated);
    }
    return;
}

var initializeDatabase = builder.Configuration.GetValue<bool?>("Database:InitializeOnStartup")
    ?? app.Environment.IsDevelopment();
if (initializeDatabase)
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<SimInventoryDbContext>();
    await SchemaMigrator.MigrateAsync(db, scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Migrations"));
    if (builder.Configuration.GetValue<bool?>("Database:SeedDemoData") ?? app.Environment.IsDevelopment())
        await DemoDataSeeder.SeedAsync(db, includeBilling: true, DateOnly.FromDateTime(DateTime.UtcNow));
}

app.MapGet("/api/health", () => Results.Ok(new { status = "ok", service = "sim-inventory-api" }));

app.MapPost("/api/auth/google", async (
    GoogleCredentialRequest request, IConfiguration configuration, SimInventoryDbContext db,
    TokenService tokens) =>
{
    var clientId = configuration["Authentication:GoogleClientId"];
    if (string.IsNullOrWhiteSpace(clientId))
        return Results.Problem("Google sign-in is not configured. Set Authentication:GoogleClientId.", statusCode: 503);

    GoogleJsonWebSignature.Payload payload;
    try
    {
        payload = await GoogleJsonWebSignature.ValidateAsync(request.Credential,
            new GoogleJsonWebSignature.ValidationSettings { Audience = new[] { clientId } });
    }
    catch (Exception)
    {
        // Record the rejected attempt without persisting the submitted credential.
        await AuditWriter.WriteAsync(db, new ClaimsPrincipal(), "login_rejected_invalid_google_token",
            "auth", "google", "{\"reason\":\"token_validation_failed\"}");
        await db.SaveChangesAsync();
        return Results.Unauthorized();
    }

    if (payload.EmailVerified != true || string.IsNullOrWhiteSpace(payload.Email))
        return Results.Unauthorized();

    var email = payload.Email.Trim().ToLowerInvariant();
    var user = await db.Users.SingleOrDefaultAsync(x => x.Email == email);
    if (user is null)
    {
        var bootstrapEmail = configuration["Authentication:BootstrapAdminEmail"]?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(bootstrapEmail) || email != bootstrapEmail || await db.Users.AnyAsync())
        {
            var deniedActor = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.Email, email)
            }));
            await AuditWriter.WriteAsync(db, deniedActor, "login_rejected_unprovisioned", "auth", email,
                "{\"reason\":\"account_not_provisioned\"}");
            await db.SaveChangesAsync();
            return Results.Json(new { message = "This Google account has not been provisioned. Ask an administrator to create it." },
                statusCode: StatusCodes.Status403Forbidden);
        }

        user = new AppUser
        {
            Email = email,
            DisplayName = string.IsNullOrWhiteSpace(payload.Name) ? email : payload.Name,
            Role = UserRole.Administrator,
            IsActive = true
        };
        db.Users.Add(user);
        await AuditWriter.WriteAsync(db, new ClaimsPrincipal(), "bootstrap_admin_created", "user", user.Id.ToString(), "{\"source\":\"configured bootstrap email\"}");
        await db.SaveChangesAsync();
    }

    if (!user.IsActive)
    {
        var deniedActor = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.Email, email)
        }));
        await AuditWriter.WriteAsync(db, deniedActor, "login_rejected_disabled", "auth", user.Id.ToString(),
            "{\"reason\":\"account_disabled\"}");
        await db.SaveChangesAsync();
        return Results.Json(new { message = "This account has been disabled. Contact an administrator." },
            statusCode: StatusCodes.Status403Forbidden);
    }

    var auditActor = new ClaimsPrincipal(new ClaimsIdentity(new[]
    {
        new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
        new Claim(ClaimTypes.Email, user.Email)
    }));
    await AuditWriter.WriteAsync(db, auditActor, "login_successful", "user", user.Id.ToString(), "{}");
    await db.SaveChangesAsync();

    return Results.Ok(new AuthResponse("authenticated",
        tokens.CreateToken(user), user.Email, user.DisplayName, user.Role.ToString()));
}).RequireRateLimiting("auth");

app.MapGet("/api/auth/me", async (ClaimsPrincipal principal, SimInventoryDbContext db) =>
{
    var user = await CurrentUserAsync(principal, db);
    return user is null ? Results.Unauthorized() : Results.Ok(new
    {
        user.Id, user.Email, user.DisplayName, role = user.Role.ToString(), user.IsActive, user.Department
    });
}).RequireAuthorization("Session");

app.MapGet("/api/admin/users", async (SimInventoryDbContext db) =>
    Results.Ok(await db.Users.AsNoTracking().OrderBy(x => x.Email)
        .Select(x => new { x.Id, x.Email, x.DisplayName, role = x.Role.ToString(), x.IsActive, x.CreatedAt, x.Department })
        .ToListAsync())).RequireAuthorization("Administrators");

app.MapPost("/api/admin/users", async (CreateUserRequest request, ClaimsPrincipal principal, SimInventoryDbContext db) =>
{
    var email = request.Email.Trim().ToLowerInvariant();
    if (string.IsNullOrWhiteSpace(email) || !email.Contains('@') || string.IsNullOrWhiteSpace(request.DisplayName))
        return Results.BadRequest(new { message = "A valid email and display name are required." });
    if (!Enum.IsDefined(request.Role)) return Results.BadRequest(new { message = "Invalid role." });
    if (await db.Users.AnyAsync(x => x.Email == email))
        return Results.Conflict(new { message = "An account for this email already exists." });

    var department = string.IsNullOrWhiteSpace(request.Department) ? null : request.Department.Trim();
    if (request.Role == UserRole.DepartmentalManager && department is null)
        return Results.BadRequest(new { message = "A Departmental Manager must be assigned a department." });
    var user = new AppUser { Email = email, DisplayName = request.DisplayName.Trim(), Role = request.Role, Department = department };
    db.Users.Add(user);
    await AuditWriter.WriteAsync(db, principal, "user_created", "user", user.Id.ToString(),
        System.Text.Json.JsonSerializer.Serialize(new { user.Email, role = user.Role.ToString(), user.Department }));
    await db.SaveChangesAsync();
    return Results.Created($"/api/admin/users/{user.Id}", new { user.Id, user.Email, user.DisplayName, role = user.Role.ToString(), user.IsActive, user.Department });
}).RequireAuthorization("Administrators");

app.MapPut("/api/admin/users/{id:guid}", async (Guid id, UpdateUserRequest request, ClaimsPrincipal principal, SimInventoryDbContext db) =>
{
    var target = await db.Users.SingleOrDefaultAsync(x => x.Id == id);
    if (target is null) return Results.NotFound();
    if (!Enum.IsDefined(request.Role)) return Results.BadRequest(new { message = "Invalid role." });
    var actorId = Guid.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), out var parsed) ? parsed : Guid.Empty;
    if (target.Id == actorId && (!request.IsActive || request.Role != UserRole.Administrator))
        return Results.BadRequest(new { message = "You cannot disable your own account or remove your own administrator role." });

    if (target.Role == UserRole.Administrator && target.IsActive &&
        (!request.IsActive || request.Role != UserRole.Administrator) &&
        await db.Users.CountAsync(x => x.IsActive && x.Role == UserRole.Administrator) <= 1)
        return Results.BadRequest(new { message = "The last active administrator cannot be disabled or demoted." });

    var nextDepartment = request.Department is null ? target.Department
        : string.IsNullOrWhiteSpace(request.Department) ? null : request.Department.Trim();
    if (request.Role == UserRole.DepartmentalManager && nextDepartment is null)
        return Results.BadRequest(new { message = "A Departmental Manager must be assigned a department." });
    var before = new { role = target.Role.ToString(), target.IsActive, target.Department };
    target.Department = nextDepartment;
    target.Role = request.Role;
    target.IsActive = request.IsActive;
    target.DisabledAt = request.IsActive ? null : DateTimeOffset.UtcNow;
    target.UpdatedAt = DateTimeOffset.UtcNow;
    await AuditWriter.WriteAsync(db, principal, "user_updated", "user", target.Id.ToString(),
        System.Text.Json.JsonSerializer.Serialize(new { before, after = new { role = target.Role.ToString(), target.IsActive, target.Department } }));
    await db.SaveChangesAsync();
    return Results.Ok(new { target.Id, target.Email, target.DisplayName, role = target.Role.ToString(), target.IsActive, target.Department });
}).RequireAuthorization("Administrators");

app.MapGet("/api/admin/audit", async (SimInventoryDbContext db, long? beforeId, int? take) =>
    Results.Ok(await db.AuditEvents.AsNoTracking()
        .Where(x => beforeId == null || x.Id < beforeId)
        .OrderByDescending(x => x.Id).Take(Math.Clamp(take ?? 100, 1, 500))
        .Select(x => new { x.Id, x.ActorEmail, x.Action, x.EntityType, x.EntityId, x.Details, x.CreatedAt, x.PreviousHash, x.Hash })
        .ToListAsync())).RequireAuthorization("Administrators");

app.MapGet("/api/reports/summary", async (SimInventoryDbContext db) =>
{
    var sims = await db.Sims.AsNoTracking().ToListAsync();
    var employees = await db.Employees.AsNoTracking().ToListAsync();
    var assignments = await db.Assignments.AsNoTracking()
        .Include(x => x.Sim).Include(x => x.Employee)
        .OrderByDescending(x => x.AssignedAt).ToListAsync();

    var today = DateOnly.FromDateTime(DateTime.UtcNow);
    var activeSims = sims.Where(x => x.Status != SimStatus.Deactivated).ToList();
    var activeAssignments = assignments.Where(x => x.ReturnedAt == null).ToList();
    var byOperator = sims.GroupBy(x => string.IsNullOrWhiteSpace(x.Operator) ? "Unspecified" : x.Operator)
        .Select(group => new
        {
            name = group.Key, simCount = group.Count(),
            monthlyCost = group.Where(x => x.Status != SimStatus.Deactivated).Sum(x => x.MonthlyCost),
            allocated = group.Count(x => x.Status == SimStatus.Allocated),
            available = group.Count(x => x.Status == SimStatus.Available)
        }).OrderByDescending(x => x.monthlyCost).ToList();
    var byCostCentre = sims.GroupBy(x => string.IsNullOrWhiteSpace(x.CostCentre) ? "Unspecified" : x.CostCentre)
        .Select(group => new
        {
            name = group.Key, simCount = group.Count(),
            monthlyCost = group.Where(x => x.Status != SimStatus.Deactivated).Sum(x => x.MonthlyCost),
            allocated = group.Count(x => x.Status == SimStatus.Allocated),
            available = group.Count(x => x.Status == SimStatus.Available)
        }).OrderByDescending(x => x.monthlyCost).ToList();
    var recentAssignments = assignments.Take(100).Select(x => new
    {
        x.Id, simPhoneNumber = x.Sim.PhoneNumber, x.Sim.Operator,
        employeeNumber = x.Employee.EmployeeNumber, employeeName = x.Employee.FullName,
        x.AssignedAt, x.ReturnedAt, isActive = x.ReturnedAt == null
    }).ToList();

    return Results.Ok(new
    {
        generatedOn = DateTimeOffset.UtcNow,
        inventory = new
        {
            total = sims.Count,
            active = activeSims.Count,
            available = sims.Count(x => x.Status == SimStatus.Available),
            allocated = sims.Count(x => x.Status == SimStatus.Allocated),
            suspended = sims.Count(x => x.Status == SimStatus.Suspended),
            deactivated = sims.Count(x => x.Status == SimStatus.Deactivated),
            monthlyCommittedCost = activeSims.Sum(x => x.MonthlyCost)
        },
        employees = new
        {
            total = employees.Count,
            active = employees.Count(x => x.Status == EmploymentStatus.Active),
            inactive = employees.Count(x => x.Status != EmploymentStatus.Active)
        },
        allocations = new
        {
            active = activeAssignments.Count,
            historical = assignments.Count,
            returned = assignments.Count(x => x.ReturnedAt != null)
        },
        contracts = new
        {
            overdue = activeSims.Count(x => x.ContractEnd.HasValue && x.ContractEnd.Value < today),
            expiringWithin30Days = activeSims.Count(x => x.ContractEnd.HasValue &&
                x.ContractEnd.Value >= today && x.ContractEnd.Value <= today.AddDays(30))
        },
        byOperator, byCostCentre, recentAssignments
    });
}).RequireAuthorization("Session");

app.MapGet("/api/intelligence/alerts", async (SimInventoryDbContext db) =>
{
    var sims = await db.Sims.AsNoTracking().ToListAsync();
    var assignments = await db.Assignments.AsNoTracking().ToListAsync();
    var employees = await db.Employees.AsNoTracking().ToListAsync();
    var today = DateOnly.FromDateTime(DateTime.UtcNow);
    return Results.Ok(SimAssetIntelligence.Evaluate(sims, assignments, employees, today));
}).RequireAuthorization("Session");

app.MapGet("/api/sims", async (SimInventoryDbContext db) =>
    Results.Ok(await db.Sims.AsNoTracking().OrderBy(x => x.Id).ToListAsync()))
    .RequireAuthorization("Session");

// SIM records are maintained by administrators (use case diagram, Figure 4.1).
app.MapPost("/api/sims", async (Sim sim, ClaimsPrincipal principal, SimInventoryDbContext db) =>
{
    if (string.IsNullOrWhiteSpace(sim.Iccid) || string.IsNullOrWhiteSpace(sim.PhoneNumber))
        return Results.BadRequest(new { message = "ICCID and phone number are required." });
    if (sim.MonthlyCost < 0)
        return Results.BadRequest(new { message = "Monthly cost cannot be negative." });
    if (sim.ContractStart is { } cs && sim.ContractEnd is { } ce && ce < cs)
        return Results.BadRequest(new { message = "Contract end cannot be before contract start." });
    sim.Iccid = sim.Iccid.Trim();
    sim.PhoneNumber = sim.PhoneNumber.Trim();
    if (await db.Sims.AnyAsync(x => x.Iccid == sim.Iccid || x.PhoneNumber == sim.PhoneNumber))
        return Results.Conflict(new { message = "A SIM with that ICCID or phone number already exists." });

    sim.Id = 0;
    sim.Status = SimStatus.Available;
    await using var transaction = await db.Database.BeginTransactionAsync();
    db.Sims.Add(sim);
    try { await db.SaveChangesAsync(); }
    catch (DbUpdateException ex) when (IsUniqueViolation(ex))
    {
        // Two registrations of the same identity raced past the check above; the unique index decided.
        return Results.Conflict(new { message = "A SIM with that ICCID or phone number already exists." });
    }
    await AuditWriter.WriteAsync(db, principal, "sim_registered", "sim", sim.Id.ToString(),
        System.Text.Json.JsonSerializer.Serialize(new { sim.Operator, sim.PlanType, sim.CostCentre }));
    await transaction.CommitAsync();
    return Results.Created($"/api/sims/{sim.Id}", sim);
}).RequireAuthorization("Administrators");

// Commercial details can change (plan, cost, contract). Phone number and ICCID identify the SIM and cannot.
app.MapPut("/api/sims/{id:int}", async (int id, UpdateSimRequest request, ClaimsPrincipal principal, SimInventoryDbContext db) =>
{
    if (string.IsNullOrWhiteSpace(request.Operator) || string.IsNullOrWhiteSpace(request.PlanType))
        return Results.BadRequest(new { message = "Operator and plan type are required." });
    if (request.MonthlyCost < 0)
        return Results.BadRequest(new { message = "Monthly cost cannot be negative." });
    if (request.ContractStart is { } cs && request.ContractEnd is { } ce && ce < cs)
        return Results.BadRequest(new { message = "Contract end cannot be before contract start." });
    await using var transaction = await db.Database.BeginTransactionAsync();
    var sim = await db.Sims.SingleOrDefaultAsync(x => x.Id == id);
    if (sim is null) return Results.NotFound();
    if (sim.Status == SimStatus.Deactivated)
        return Results.Conflict(new { message = "A deactivated SIM is a closed record and cannot be edited." });
    var before = new { sim.Operator, sim.PlanType, sim.MonthlyCost, sim.ContractStart, sim.ContractEnd, sim.CostCentre };
    sim.Operator = request.Operator.Trim();
    sim.PlanType = request.PlanType.Trim();
    sim.MonthlyCost = Math.Round(request.MonthlyCost, 2);
    sim.ContractStart = request.ContractStart;
    sim.ContractEnd = request.ContractEnd;
    sim.CostCentre = (request.CostCentre ?? string.Empty).Trim();
    var after = new { sim.Operator, sim.PlanType, sim.MonthlyCost, sim.ContractStart, sim.ContractEnd, sim.CostCentre };
    if (before.Equals(after)) return Results.Ok(sim);
    await db.SaveChangesAsync();
    await AuditWriter.WriteAsync(db, principal, "sim_updated", "sim", sim.Id.ToString(),
        System.Text.Json.JsonSerializer.Serialize(new { before, after }));
    await transaction.CommitAsync();
    return Results.Ok(sim);
}).RequireAuthorization("Administrators");

// Lifecycle: Available <-> Suspended (lost, damaged, under investigation), Allocated <-> Suspended while held,
// and Deactivated as the terminal state once the SIM has been returned. Allocated is reached only by allocation.
app.MapPost("/api/sims/{id:int}/status", async (int id, ChangeSimStatusRequest request, ClaimsPrincipal principal, SimInventoryDbContext db) =>
{
    var reason = (request.Reason ?? string.Empty).Trim();
    if (reason.Length < 3 || reason.Length > 500)
        return Results.BadRequest(new { message = "Give a reason of 3 to 500 characters for the status change." });
    if (!Enum.IsDefined(request.Status) || request.Status == SimStatus.Allocated)
        return Results.BadRequest(new { message = "Use allocation to give a SIM to an employee. Choose Available, Suspended or Deactivated." });
    await using var transaction = await db.Database.BeginTransactionAsync();
    var sim = await db.Sims.SingleOrDefaultAsync(x => x.Id == id);
    if (sim is null) return Results.NotFound();
    if (sim.Status == SimStatus.Deactivated)
        return Results.Conflict(new { message = "A deactivated SIM cannot be reactivated. Register a replacement SIM instead." });
    var held = await db.Assignments.AnyAsync(x => x.SimId == id && x.ReturnedAt == null);
    var target = request.Status;
    if (target == SimStatus.Deactivated && held)
        return Results.Conflict(new { message = "Return the SIM from its current holder before deactivating it." });
    if (target == SimStatus.Available && held) target = SimStatus.Allocated; // lifting a suspension on a held SIM
    if (target == sim.Status)
        return Results.Conflict(new { message = $"The SIM is already {sim.Status}." });
    var from = sim.Status;
    sim.Status = target;
    await db.SaveChangesAsync();
    await AuditWriter.WriteAsync(db, principal, "sim_status_changed", "sim", sim.Id.ToString(),
        System.Text.Json.JsonSerializer.Serialize(new { from = from.ToString(), to = target.ToString(), reason, heldByEmployee = held }));
    await transaction.CommitAsync();
    return Results.Ok(new { sim.Id, status = sim.Status.ToString() });
}).RequireAuthorization("Administrators");

app.MapGet("/api/employees", async (SimInventoryDbContext db) =>
    Results.Ok(await db.Employees.AsNoTracking().OrderBy(x => x.EmployeeNumber)
        .Select(x => new { x.Id, x.EmployeeNumber, x.FullName, x.Email, x.Department, x.CostCentre, status = x.Status.ToString(), x.Source, x.LastSyncedAt })
        .ToListAsync())).RequireAuthorization("Session");

app.MapGet("/api/allocations", async (SimInventoryDbContext db) =>
    Results.Ok(await db.Assignments.AsNoTracking().Include(x => x.Sim).Include(x => x.Employee)
        .OrderByDescending(x => x.AssignedAt)
        .Select(x => new
        {
            x.Id, x.SimId, simPhoneNumber = x.Sim.PhoneNumber, simIccid = x.Sim.Iccid,
            x.EmployeeId, employeeNumber = x.Employee.EmployeeNumber, employeeName = x.Employee.FullName,
            x.AssignedAt, x.ReturnedAt, x.AssignedByUserId, x.ReturnedByUserId, x.Notes, isActive = x.ReturnedAt == null
        }).ToListAsync())).RequireAuthorization("Session");

app.MapPost("/api/allocations", async (AllocateSimRequest request, ClaimsPrincipal principal, SimInventoryDbContext db) =>
{
    await using var transaction = await db.Database.BeginTransactionAsync();
    var sim = await db.Sims.SingleOrDefaultAsync(x => x.Id == request.SimId);
    if (sim is null) return Results.NotFound(new { message = "SIM not found." });
    var employee = await db.Employees.SingleOrDefaultAsync(x => x.Id == request.EmployeeId);
    if (employee is null) return Results.NotFound(new { message = "Employee not found." });
    var scope = await DepartmentScopeAsync(principal, db, employee);
    if (scope is not null) return scope;
    if (employee.Status != EmploymentStatus.Active)
        return Results.Conflict(new { message = "Only active employees can receive a SIM." });
    if (sim.Status != SimStatus.Available || await db.Assignments.AnyAsync(x => x.SimId == sim.Id && x.ReturnedAt == null))
        return Results.Conflict(new { message = "This SIM is not available for allocation." });
    var actorId = Guid.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!);
    var assignment = new SimAssignment { SimId = sim.Id, EmployeeId = employee.Id, AssignedByUserId = actorId, Notes = request.Notes?.Trim() ?? string.Empty };
    sim.Status = SimStatus.Allocated;
    db.Assignments.Add(assignment);
    try { await db.SaveChangesAsync(); }
    catch (DbUpdateException ex) when (IsUniqueViolation(ex))
    {
        // A concurrent request allocated the same SIM first; the one-open-assignment index rejected this one.
        return Results.Conflict(new { message = "This SIM is not available for allocation." });
    }
    // Written after the save so the event records the real assignment ID (defect D-07), in the same transaction.
    await AuditWriter.WriteAsync(db, principal, "sim_allocated", "assignment", assignment.Id.ToString(),
        System.Text.Json.JsonSerializer.Serialize(new { simId = sim.Id, employeeId = employee.Id, employee.EmployeeNumber }));
    await transaction.CommitAsync();
    return Results.Created($"/api/allocations/{assignment.Id}", new { assignment.Id, assignment.SimId, assignment.EmployeeId, assignment.AssignedAt });
}).RequireAuthorization("Managers");

app.MapPost("/api/allocations/{id:int}/return", async (int id, ClaimsPrincipal principal, SimInventoryDbContext db) =>
{
    await using var transaction = await db.Database.BeginTransactionAsync();
    var assignment = await db.Assignments.Include(x => x.Sim).Include(x => x.Employee).SingleOrDefaultAsync(x => x.Id == id);
    if (assignment is null) return Results.NotFound();
    var scope = await DepartmentScopeAsync(principal, db, assignment.Employee);
    if (scope is not null) return scope;
    if (assignment.ReturnedAt is not null) return Results.Conflict(new { message = "This allocation has already been returned." });
    var actorId = Guid.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!);
    assignment.ReturnedAt = DateTimeOffset.UtcNow;
    assignment.ReturnedByUserId = actorId;
    // A suspended SIM stays suspended after it comes back; only a normal SIM returns to the available pool.
    if (assignment.Sim.Status == SimStatus.Allocated) assignment.Sim.Status = SimStatus.Available;
    await db.SaveChangesAsync();
    await AuditWriter.WriteAsync(db, principal, "sim_returned", "assignment", assignment.Id.ToString(),
        System.Text.Json.JsonSerializer.Serialize(new { assignment.SimId, assignment.EmployeeId }));
    await transaction.CommitAsync();
    return Results.Ok(new { assignment.Id, assignment.ReturnedAt, status = assignment.Sim.Status.ToString() });
}).RequireAuthorization("Managers");

app.MapPost("/api/allocations/{id:int}/reassign", async (int id, ReassignSimRequest request, ClaimsPrincipal principal, SimInventoryDbContext db) =>
{
    await using var transaction = await db.Database.BeginTransactionAsync();
    var previous = await db.Assignments.Include(x => x.Sim).Include(x => x.Employee).SingleOrDefaultAsync(x => x.Id == id);
    if (previous is null) return Results.NotFound();
    if (previous.ReturnedAt is not null) return Results.Conflict(new { message = "Only an active allocation can be reassigned." });
    var nextEmployee = await db.Employees.SingleOrDefaultAsync(x => x.Id == request.EmployeeId);
    if (nextEmployee is null) return Results.NotFound(new { message = "Employee not found." });
    var scope = await DepartmentScopeAsync(principal, db, previous.Employee, nextEmployee);
    if (scope is not null) return scope;
    if (nextEmployee.Status != EmploymentStatus.Active)
        return Results.Conflict(new { message = "Only active employees can receive a SIM." });
    if (previous.EmployeeId == nextEmployee.Id)
        return Results.BadRequest(new { message = "Choose a different employee for reassignment." });
    if (previous.Sim.Status == SimStatus.Suspended)
        return Results.Conflict(new { message = "A suspended SIM cannot be reassigned. Lift the suspension or return it first." });

    var actorId = Guid.Parse(principal.FindFirstValue(ClaimTypes.NameIdentifier)!);
    previous.ReturnedAt = DateTimeOffset.UtcNow;
    previous.ReturnedByUserId = actorId;
    // Close the old assignment first so the one-open-assignment index never sees two open rows.
    await db.SaveChangesAsync();
    var next = new SimAssignment
    {
        SimId = previous.SimId, EmployeeId = nextEmployee.Id, AssignedByUserId = actorId,
        Notes = request.Notes?.Trim() ?? string.Empty
    };
    db.Assignments.Add(next);
    previous.Sim.Status = SimStatus.Allocated;
    await db.SaveChangesAsync();
    await AuditWriter.WriteAsync(db, principal, "sim_reassigned", "assignment", next.Id.ToString(),
        System.Text.Json.JsonSerializer.Serialize(new { simId = previous.SimId, previousAssignmentId = previous.Id, fromEmployeeId = previous.EmployeeId, toEmployeeId = nextEmployee.Id }));
    await transaction.CommitAsync();
    return Results.Created($"/api/allocations/{next.Id}", new { next.Id, next.SimId, next.EmployeeId, next.AssignedAt });
}).RequireAuthorization("Managers");

app.MapGet("/api/admin/audit/verify", async (SimInventoryDbContext db) =>
{
    var events = await db.AuditEvents.AsNoTracking().OrderBy(x => x.Id).ToListAsync();
    var valid = AuditChainRecovery.Verify(events, out var evidence, out var checkpointId, out var invalidEventId);
    var recovered = valid && checkpointId.HasValue;
    return Results.Ok(new
    {
        valid,
        status = !valid ? "verification_failed" : recovered ? "recovered_with_historical_fork" : "valid",
        checkedEvents = valid ? events.Count : events.TakeWhile(x => x.Id != invalidEventId).Count(),
        firstInvalidEventId = invalidEventId,
        recoveryEventId = checkpointId,
        historicalFork = evidence
    });
}).RequireAuthorization("Administrators");

app.MapPost("/api/admin/audit/recover", async (ClaimsPrincipal principal, SimInventoryDbContext db) =>
{
    await using var transaction = await db.Database.BeginTransactionAsync();
    try
    {
        const long appendLockKey = 73482190651234L;
        await db.Database.ExecuteSqlRawAsync($"SELECT pg_advisory_xact_lock({appendLockKey})");
        var events = await db.AuditEvents.OrderBy(x => x.Id).ToListAsync();

        if (events.Any(x => x.Action == AuditChainRecovery.CheckpointAction))
            return Results.Conflict(new { message = "An audit recovery checkpoint already exists. Refresh verification instead." });

        if (!AuditChainRecovery.TryBuildEvidence(events, out var evidence, out var reason))
            return Results.Conflict(new { message = reason });

        var email = principal.FindFirstValue(ClaimTypes.Email) ?? "system";
        var actorIdText = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        Guid? actorId = Guid.TryParse(actorIdText, out var parsed) ? parsed : null;
        var details = System.Text.Json.JsonSerializer.Serialize(evidence);
        var created = AuditHash.NormalizeTimestamp(DateTimeOffset.UtcNow);
        var previousHash = events[^1].Hash;
        var hash = AuditHash.ComputeHash(previousHash, created, email,
            AuditChainRecovery.CheckpointAction, "audit_chain", "historical-fork", details);

        db.AuditEvents.Add(new AuditEvent
        {
            ActorUserId = actorId,
            ActorEmail = email,
            Action = AuditChainRecovery.CheckpointAction,
            EntityType = "audit_chain",
            EntityId = "historical-fork",
            Details = details,
            CreatedAt = created,
            PreviousHash = previousHash,
            Hash = hash
        });
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return Results.Ok(new { message = "Recovery checkpoint recorded. Original audit events were preserved.", recoveryEventId = db.AuditEvents.Local.OrderByDescending(x => x.Id).First().Id, historicalFork = evidence });
    }
    catch
    {
        await transaction.RollbackAsync();
        throw;
    }
}).RequireAuthorization("Administrators");

app.MapDirectoryEndpoints();
app.MapCostIntelligenceEndpoints();
app.MapSimImportEndpoints();

static bool IsUniqueViolation(DbUpdateException ex) =>
    ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

// Departmental Managers may change custody only for employees in their own department.
// Administrators are not scoped. Returns a 403 result when the action is out of scope, otherwise null.
static async Task<IResult?> DepartmentScopeAsync(ClaimsPrincipal principal, SimInventoryDbContext db, params Employee[] employees)
{
    if (principal.IsInRole(nameof(UserRole.Administrator))) return null;
    var user = await CurrentUserAsync(principal, db);
    if (user is null) return Results.Unauthorized();
    if (string.IsNullOrWhiteSpace(user.Department))
        return Results.Json(new { message = "Your account has no department assigned. Ask an administrator to set it." }, statusCode: StatusCodes.Status403Forbidden);
    var outside = employees.FirstOrDefault(e => !string.Equals(e.Department.Trim(), user.Department.Trim(), StringComparison.OrdinalIgnoreCase));
    return outside is null ? null : Results.Json(new
    {
        message = $"{outside.FullName} is in {outside.Department}. You can manage SIM custody only for {user.Department}."
    }, statusCode: StatusCodes.Status403Forbidden);
}

static Task<AppUser?> CurrentUserAsync(ClaimsPrincipal principal, SimInventoryDbContext db)
{
    var idText = principal.FindFirstValue(ClaimTypes.NameIdentifier);
    return Guid.TryParse(idText, out var id)
        ? db.Users.SingleOrDefaultAsync(x => x.Id == id && x.IsActive)
        : Task.FromResult<AppUser?>(null);
}

app.Run();

public partial class Program { }
