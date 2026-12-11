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
app.MapWorkspaceApi();
app.MapRulesApi();

app.Logger.LogInformation("ExtractIQ storage folder: {Root}", app.Services.GetRequiredService<StorageService>().Root);
app.Run();
//