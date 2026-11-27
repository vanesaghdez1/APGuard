using System.Text.Json.Serialization;
using APGuard.Api.Endpoints;
using APGuard.Infrastructure;
using APGuard.Infrastructure.Data;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddApGuardInfrastructure(builder.Configuration);

// Up to 5 files of 20 MB per upload request.
const long MaxRequestBytes = 110L * 1024 * 1024;
builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = MaxRequestBytes);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = MaxRequestBytes);

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    o.SerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
});
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddCors(o => o.AddDefaultPolicy(p =>
    p.WithOrigins(builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? ["http://localhost:5173"])
     .AllowAnyHeader().AllowAnyMethod()));
builder.Services.AddHealthChecks().AddDbContextCheck<ApGuardDbContext>();

var app = builder.Build();

// Schema changes go through EF Core migrations (src/APGuard.Infrastructure/Migrations).
if (app.Configuration.GetValue("Database:MigrateOnStartup", true))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<ApGuardDbContext>();
    await db.Database.MigrateAsync();
    if (app.Configuration.GetValue("Database:SeedDemoData", app.Environment.IsDevelopment()))
        await SeedData.EnsureSeededAsync(db);
}

if (app.Environment.IsDevelopment()) app.MapOpenApi();

app.UseExceptionHandler();
app.UseCors();
app.UseDefaultFiles();   // the built React app is copied to wwwroot in the container image
app.UseStaticFiles();

app.MapHealthChecks("/health");
app.MapInvoiceEndpoints();
// Client-side routes get the SPA; unknown /api routes stay 404.
app.MapFallbackToFile("{*path:regex(^(?!api/).*$)}", "index.html");

app.Run();

public partial class Program;
