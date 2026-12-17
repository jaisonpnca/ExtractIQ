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

    /// <summary>
    /// Runs work that has its own transaction again when SQL Server picks it as a deadlock victim (error 1205).
    /// Uploads and saves run in parallel, so this can happen now and then; the work is rolled back before each try.
    /// </summary>
    public static async Task<T> RetryDeadlockAsync<T>(Func<Task<T>> work, CancellationToken ct = default, int tries = 4)
    {
        for (var i = 1; ; i++)
        {
            try { return await work(); }
            catch (SqlException e) when (e.Number == 1205 && i < tries)
            {
                await Task.Delay(Random.Shared.Next(50, 200) * i, ct);
            }
        }
    }

    /// <summary>
    /// Takes the database-wide lock that lets only one remove (replace or clear) run at a time, until the transaction ends.
    /// Removes touch the same tables in a different order from each other, so running them together deadlocks.
    /// </summary>
    public static Task LockRemovesAsync(SqlConnection c, SqlTransaction tx) =>
        Dapper.SqlMapper.ExecuteAsync(c, "EXEC sp_getapplock @Resource = N'xiq.remove', @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 120000;", transaction: tx);
}
