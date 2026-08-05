using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Backend.Controllers;

// Report snapshots (AC5).
// The customer shows these reports to their board and to external auditors. If the numbers change
// after a report was already shared it looks like the data was manipulated, so a saved snapshot has
// to stay exactly the same forever - even when orders get cancelled or contributions get edited
// later. We keep the live analytics screen dynamic and only freeze the copies the user saves.
[ApiController]
[Route("api/reports")]
public class ReportsController : ControllerBase
{
    private readonly string _connectionString;

    public ReportsController(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("DefaultConnection")
            ?? Environment.GetEnvironmentVariable("DATABASE_URL")
            ?? throw new InvalidOperationException("Database connection string not found");
    }

    public class SnapshotRequest
    {
        public string ReportType { get; set; } = string.Empty;
        public DateTime? StartDate { get; set; }
        public DateTime? EndDate { get; set; }
        public int? ContributorId { get; set; }
    }

    // SHA-256 gives a "fingerprint" of the data - if even one character changes, the fingerprint
    // changes (learned this from the crypto docs). It is one-way, so we can't get the data back out
    // of it, but we don't need to - we only need to detect if something changed.
    public static string ComputeChecksum(string dataJson)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(dataJson));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    // POST /api/reports/snapshots
    // Saves a locked copy of a report. We re-run the report here so the snapshot holds the real
    // numbers for those filters, then store the serialized result together with its fingerprint.
    [HttpPost("snapshots")]
    public async Task<IActionResult> CreateSnapshot([FromBody] SnapshotRequest request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.ReportType))
        {
            return BadRequest(new { error = "reportType is required" });
        }

        if (request.ReportType != "daily_contributions"
            && request.ReportType != "historical_orders"
            && request.ReportType != "weekly_champions")
        {
            return BadRequest(new { error = "unknown reportType: " + request.ReportType });
        }

        try
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await EnsureSnapshotTableAsync(connection);

            var rows = await RunReportAsync(connection, request);

            // This exact string is what we store AND what we hash. On verification we hash the
            // stored string again - not a re-serialized object - because the key order could come
            // out different and then the fingerprint would change even though the data did not.
            var dataJson = JsonSerializer.Serialize(rows);
            var paramsJson = JsonSerializer.Serialize(new
            {
                startDate = request.StartDate,
                endDate = request.EndDate,
                contributorId = request.ContributorId
            });
            var checksum = ComputeChecksum(dataJson);

            const string insertSql = @"
                INSERT INTO report_snapshots (report_type, params_json, data_json, checksum, generated_at)
                VALUES (@reportType, @paramsJson, @dataJson, @checksum, NOW())
                RETURNING id, generated_at";

            await using var command = new NpgsqlCommand(insertSql, connection);
            command.Parameters.AddWithValue("reportType", request.ReportType);
            command.Parameters.AddWithValue("paramsJson", paramsJson);
            command.Parameters.AddWithValue("dataJson", dataJson);
            command.Parameters.AddWithValue("checksum", checksum);

            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
            {
                return StatusCode(500, new { error = "snapshot was not saved" });
            }

            return Ok(new
            {
                id = reader.GetInt32(0),
                generatedAt = reader.GetDateTime(1),
                checksum
            });
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = "could not save snapshot", detail = ex.Message });
        }
    }

    // GET /api/reports/snapshots
    // Only the list info - sending the full data of every snapshot here felt wasteful when the table
    // just shows the date, the type and the filters.
    [HttpGet("snapshots")]
    public async Task<IActionResult> GetSnapshots()
    {
        try
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await EnsureSnapshotTableAsync(connection);

            const string sql = @"
                SELECT id, report_type, params_json, generated_at
                FROM report_snapshots
                ORDER BY generated_at DESC";

            await using var command = new NpgsqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync();

            var snapshots = new List<object>();
            while (await reader.ReadAsync())
            {
                snapshots.Add(new
                {
                    id = reader.GetInt32(0),
                    reportType = reader.GetString(1),
                    parameters = JsonDocument.Parse(reader.GetString(2)).RootElement.Clone(),
                    generatedAt = reader.GetDateTime(3)
                });
            }

            return Ok(snapshots);
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = "could not load snapshots", detail = ex.Message });
        }
    }

    // GET /api/reports/snapshots/{id}
    // Returns the frozen data plus the integrity check, so the screen can show the auditor that
    // nothing was modified since the day it was generated.
    [HttpGet("snapshots/{id:int}")]
    public async Task<IActionResult> GetSnapshot(int id)
    {
        try
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            await connection.OpenAsync();
            await EnsureSnapshotTableAsync(connection);

            const string sql = @"
                SELECT report_type, params_json, data_json, checksum, generated_at
                FROM report_snapshots
                WHERE id = @id";

            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("id", id);

            await using var reader = await command.ExecuteReaderAsync();
            if (!await reader.ReadAsync())
            {
                return NotFound(new { error = "snapshot " + id + " not found" });
            }

            var reportType = reader.GetString(0);
            var paramsJson = reader.GetString(1);
            var dataJson = reader.GetString(2);
            var storedChecksum = reader.GetString(3);
            var generatedAt = reader.GetDateTime(4);

            // Hash the stored string exactly as it is - that is the whole point of storing it.
            var currentChecksum = ComputeChecksum(dataJson);
            var verified = string.Equals(currentChecksum, storedChecksum, StringComparison.OrdinalIgnoreCase);

            return Ok(new
            {
                id,
                reportType,
                parameters = JsonDocument.Parse(paramsJson).RootElement.Clone(),
                data = JsonDocument.Parse(dataJson).RootElement.Clone(),
                generatedAt,
                verified
            });
        }
        catch (Exception ex)
        {
            return StatusCode(500, new { error = "could not load snapshot", detail = ex.Message });
        }
    }

    // The aggregation itself. The live analytics endpoint calls this same method with the same
    // filters, so a snapshot always holds exactly the numbers that were on the screen.
    private static async Task<List<Dictionary<string, object?>>> RunReportAsync(
        NpgsqlConnection connection, SnapshotRequest request)
    {
        var sql = request.ReportType switch
        {
            "daily_contributions" => @"
                SELECT date_trunc('day', c.created_at) AS day,
                       COUNT(*)                        AS contributions,
                       COALESCE(SUM(c.amount), 0)      AS total
                FROM contributions c
                WHERE c.cancelled = false
                  AND (@startDate IS NULL OR c.created_at >= @startDate)
                  AND (@endDate IS NULL OR c.created_at <= @endDate)
                  AND (@contributorId IS NULL OR c.contributor_id = @contributorId)
                GROUP BY 1
                ORDER BY 1",

            "historical_orders" => @"
                SELECT o.id, o.contributor_id, o.amount, o.status, o.created_at
                FROM orders o
                WHERE (@startDate IS NULL OR o.created_at >= @startDate)
                  AND (@endDate IS NULL OR o.created_at <= @endDate)
                  AND (@contributorId IS NULL OR o.contributor_id = @contributorId)
                ORDER BY o.created_at DESC",

            _ => @"
                SELECT c.contributor_id,
                       COUNT(*)                   AS contributions,
                       COALESCE(SUM(c.amount), 0) AS total
                FROM contributions c
                WHERE c.cancelled = false
                  AND (@startDate IS NULL OR c.created_at >= @startDate)
                  AND (@endDate IS NULL OR c.created_at <= @endDate)
                  AND (@contributorId IS NULL OR c.contributor_id = @contributorId)
                GROUP BY 1
                ORDER BY total DESC
                LIMIT 10"
        };

        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("startDate", (object?)request.StartDate ?? DBNull.Value);
        command.Parameters.AddWithValue("endDate", (object?)request.EndDate ?? DBNull.Value);
        command.Parameters.AddWithValue("contributorId", (object?)request.ContributorId ?? DBNull.Value);

        var rows = new List<Dictionary<string, object?>>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object?>();
            for (var i = 0; i < reader.FieldCount; i++)
            {
                row[reader.GetName(i)] = await reader.IsDBNullAsync(i) ? null : reader.GetValue(i);
            }
            rows.Add(row);
        }

        return rows;
    }

    // We don't have migrations in this project yet, so the table is created on first use.
    private static async Task EnsureSnapshotTableAsync(NpgsqlConnection connection)
    {
        const string sql = @"
            CREATE TABLE IF NOT EXISTS report_snapshots (
                id           SERIAL PRIMARY KEY,
                report_type  TEXT        NOT NULL,
                params_json  TEXT        NOT NULL,
                data_json    TEXT        NOT NULL,
                checksum     TEXT        NOT NULL,
                generated_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
            )";

        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
