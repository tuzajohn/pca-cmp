using Microsoft.Data.Sqlite;
using PCA.Modules.Invoicing.Services;
using Xunit;

namespace PCA.Modules.Invoicing.Tests;

// Runs the shared deduction SQL fragments against an in-memory SQLite copy of the
// deductions table, so the status rules the CRB reports use are checked for real.
public class DeductionSqlTests : IDisposable
{
    private readonly SqliteConnection _conn = new("Data Source=:memory:");

    public DeductionSqlTests()
    {
        _conn.Open();
        Exec(@"CREATE TABLE deductions (
                 id INTEGER PRIMARY KEY, status TEXT, isactive TEXT, rep_status TEXT,
                 is_bank_res TEXT, rep_amount NUMERIC, installmentamount NUMERIC)");

        //       status      isactive rep_status          bank  rep   installment
        Insert(1, "takenup",  "Y",  null,               null, 100,  50);   // counts 100
        Insert(2, "takenup",  "Y",  null,               null,  20,  30);   // counts 30
        Insert(3, "takenup",  "N",  null,               null, 999, 999);   // inactive
        Insert(4, "reserved", "Y",  "Pending_approval", null,  40,  40);   // pending replacement: counts 40
        Insert(5, "reserved", null, "0",                null,  60,  60);   // reservation
        Insert(6, "reserved", null, "Approved",         "Y",   70,  70);   // bank reservation
        Insert(7, "reserved", "N",  "Pending_approval", "Y",  888, 888);   // inactive
    }

    [Fact]
    public void Ded_counts_taken_up_and_pending_approval_but_not_new_or_bank_reservations()
    {
        var ded = Sum($"{DeductionSql.NotInactive} AND {DeductionSql.CountsInDed}");

        Assert.Equal(170m, ded);
    }

    [Fact]
    public void Reserved_matches_live_reservations_and_never_taken_up_ones()
    {
        var reserved = Sum($"{DeductionSql.NotInactive} AND {DeductionSql.Reserved}");

        Assert.Equal(170m, reserved);
    }

    [Fact]
    public void Ded_column_in_combined_query_excludes_new_and_bank_reservations()
    {
        // Same shape as the IPPS report's query: rows are fetched for both statuses
        // (so the reservation columns can be filled) but DED sums taken-up only.
        var ded = Scalar($@"
            SELECT SUM(CASE WHEN {DeductionSql.CountsInDed} THEN {DeductionSql.Amount} ELSE 0 END)
            FROM deductions d
            WHERE {DeductionSql.NotInactive}
              AND ({DeductionSql.TakenUp} OR {DeductionSql.Reserved})");

        Assert.Equal(170m, ded);
    }

    [Fact]
    public void Employee_989674_ded_is_only_the_active_taken_up_loan()
    {
        // Real case: the export showed DEDS 290,246.40 (reservation + active take-up).
        Exec("DELETE FROM deductions");
        Insert(1, "reserved",  "Y", "0",  "Y",  0, 240246.4m);   // new Stanbic bank reservation, rep_status 0
        Insert(2, "cancelled", "Y", null, null, 0, 7816m);
        Insert(3, "takenup",   "N", null, null, 0, 209529.95m);  // inactive
        Insert(4, "takenup",   "Y", null, null, 0, 50000m);

        Assert.Equal(50000m, Sum($"{DeductionSql.NotInactive} AND {DeductionSql.CountsInDed}"));
        Assert.Equal(240246.4m, Sum($"{DeductionSql.NotInactive} AND {DeductionSql.Reserved}"));
    }

    private decimal Sum(string where) =>
        Scalar($"SELECT SUM({DeductionSql.Amount}) FROM deductions d WHERE {where}");

    private decimal Scalar(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToDecimal(cmd.ExecuteScalar());
    }

    private void Insert(int id, string status, string? isActive, string? repStatus,
                        string? bankRes, decimal rep, decimal installment)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT INTO deductions VALUES ($id, $s, $a, $r, $b, $rep, $inst)";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$s", status);
        cmd.Parameters.AddWithValue("$a", (object?)isActive ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$r", (object?)repStatus ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$b", (object?)bankRes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rep", rep);
        cmd.Parameters.AddWithValue("$inst", installment);
        cmd.ExecuteNonQuery();
    }

    private void Exec(string sql)
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => _conn.Dispose();
}
