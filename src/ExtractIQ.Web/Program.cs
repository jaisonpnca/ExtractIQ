using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using ExtractIQ.Web.Api;
using ExtractIQ.Web.Infrastructure;
using ExtractIQ.Web.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.ResponseCompression;

/*
 * ExtractIQ concept app.
 * Everything stays on this server: PDFs in the storage folder, all data in the local SQL Server database.
 * No sign-in in the concept build: one local user (JR) is written to the audit log.
 */
var builder = WebApplication.CreateBuilder(args);

// this computer's own settings (the real SQL Server instance, for example), kept out of Git by .gitignore:
// appsettings.{Environment}.local.json, e.g. appsettings.Development.local.json. Command-line arguments still win.
builder.Configuration.AddJsonFile($"appsettings.{builder.Environment.EnvironmentName}.local.json", optional: true, reloadOnChange: true);
builder.Configuration.AddEnvironmentVariables();
builder.Configuration.AddCommandLine(args);

const long OneGb = 1L * 1024 * 1024 * 1024;
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = OneGb);
builder.Services.Configure<FormOptions>(o =>
{
    o.MultipartBodyLengthLimit = OneGb;
    o.ValueLengthLimit = int.MaxValue;
});

builder.Services.AddResponseCompression(o =>
{
    o.EnableForHttps = true;
    o.Providers.Add<BrotliCompressionProvider>();
    o.Providers.Add<GzipCompressionProvider>();
});
builder.Services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
builder.Services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
    o.SerializerOptions.NumberHandling = JsonNumberHandling.AllowReadingFromString;
});

builder.Services.AddSingleton<Db>();
builder.Services.AddSingleton<StorageService>();
builder.Services.AddSingleton<RuleCache>();
builder.Services.AddSingleton<IntelService>();
builder.Services.AddSingleton<PageService>();

var app = builder.Build();

app.UseResponseCompression();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    // the page is rebuilt often: always check for a newer copy instead of showing a cached one
    OnPrepareResponse = ctx =>
    {
        if (ctx.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            ctx.Context.Response.Headers.CacheControl = "no-cache";
    }
});

app.MapConfigApi();
app.MapDocumentsApi();
app.MapPagesApi();
app.MapRegisterApi();
app.MapVersionsApi();
app.MapWorkspaceApi();
app.MapControlsApi();
app.MapRulesApi();
app.MapMeasureApi();

await ControlsApi.LoadAsync(app.Services.GetRequiredService<Db>(), app.Services.GetRequiredService<StorageService>());   // the Controls switch saved in the database
app.Logger.LogInformation("ExtractIQ storage folder: {Root}", app.Services.GetRequiredService<StorageService>().Root);
// open the app in the browser when it starts (Development only), so the Visual Studio start button and `dotnet run` both open it.
// Switch off with "OpenBrowser": false in appsettings.json.
if (app.Environment.IsDevelopment() && app.Configuration.GetValue("OpenBrowser", true))
{
    app.Lifetime.ApplicationStarted.Register(() =>
    {
        try
        {
            var url = app.Urls.FirstOrDefault() ?? "http://localhost:5080";
            Process.Start(new ProcessStartInfo(url.Replace("0.0.0.0", "localhost").Replace("[::]", "localhost")) { UseShellExecute = true });
        }
        catch { /* no browser available: open the address by hand */ }
    });
}

app.Run();
//