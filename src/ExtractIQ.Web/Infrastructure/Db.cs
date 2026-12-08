using Microsoft.Data.SqlClient;

namespace ExtractIQ.Web.Infrastructure;

/// <summary>Opens connections to the local ExtractIQ database.</summary>
public sealed class Db
{
    private readonly string _cs;

    public Db(IConfiguration cfg)
    {
        _cs = cfg.GetConnectionString("ExtractIQ")
              ?? throw new InvalidOperationException("Connection string 'ExtractIQ' is missing in appsettings.json.");
    }

    public async Task<SqlConnection> OpenAsync(CancellationToken ct = default)
    {
        var c = new SqlConnection(_cs);
        await c.OpenAsync(ct);
        return c;
    }
}
