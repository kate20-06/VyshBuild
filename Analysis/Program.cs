using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddSingleton(NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Analysis")
    ?? throw new InvalidOperationException("Analysis connection string is missing")));
var storeUrl = builder.Configuration["Services:Storage"] ?? "http://storage:8080";
builder.Services.AddHttpClient("storage", client => client.BaseAddress = new Uri(storeUrl));
var app = builder.Build();
app.UseSwagger();
app.UseSwaggerUI();

await using (var connection = await app.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
await using (var command = new NpgsqlCommand("""
    CREATE TABLE IF NOT EXISTS build_reports (
      id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
      submission_id BIGINT NOT NULL UNIQUE,
      assignment_id TEXT NOT NULL,
      status TEXT NOT NULL CHECK (status IN ('OK','FAILED')),
      errors JSONB NOT NULL DEFAULT '[]'::jsonb,
      checked_at TIMESTAMPTZ NOT NULL DEFAULT now()
    );
    CREATE INDEX IF NOT EXISTS idx_build_reports_assignment ON build_reports(assignment_id);
    """, connection))
{
    await command.ExecuteNonQueryAsync();
}

app.MapPost("/analyze", async (AnalyzeRequest input, NpgsqlDataSource db, IHttpClientFactory factory, CancellationToken ct) =>
{
    if (input.SubmissionId <= 0 || string.IsNullOrWhiteSpace(input.AssignmentId))
        return Results.BadRequest(new { error = "INVALID_ANALYSIS_REQUEST" });

    await using var connection = await db.OpenConnectionAsync(ct);
    await using var tx = await connection.BeginTransactionAsync(ct);
    await using (var lockCommand = new NpgsqlCommand("SELECT pg_advisory_xact_lock(@id)", connection, tx))
    {
        lockCommand.Parameters.AddWithValue("id", input.SubmissionId);
        await lockCommand.ExecuteNonQueryAsync(ct);
    }
    var existing = await LoadReport(connection, input.SubmissionId, tx, ct);
    if (existing is not null)
    {
        await tx.CommitAsync(ct);
        return Results.Ok(existing);
    }

    var path = Path.GetTempFileName();
    try
    {
        var client = factory.CreateClient("storage");
        var downloaded = await DownloadWithRetry(client, input.SubmissionId, path, ct);
        if (downloaded == DownloadResult.NotFound)
            return Results.NotFound(new { error = "SUBMISSION_NOT_FOUND" });
        if (downloaded != DownloadResult.Success)
            return Results.Json(new { error = "STORAGE_UNAVAILABLE", status = "NOT_TESTED" }, statusCode: 503);

        var errors = CheckArchive(path);
        var status = errors.Count == 0 ? "OK" : "FAILED";
        long id;
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO build_reports(submission_id,assignment_id,status,errors)
            VALUES (@submission,@assignment,@status,@errors) RETURNING id
            """, connection, tx))
        {
            cmd.Parameters.AddWithValue("submission", input.SubmissionId);
            cmd.Parameters.AddWithValue("assignment", input.AssignmentId);
            cmd.Parameters.AddWithValue("status", status);
            cmd.Parameters.Add("errors", NpgsqlDbType.Jsonb).Value = JsonSerializer.Serialize(errors);
            id = (long)(await cmd.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException("No report ID returned"));
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new ReportDto(id, input.SubmissionId, input.AssignmentId, status, errors, DateTime.UtcNow));
    }
    catch (ChecksumException ex)
    {
        app.Logger.LogWarning(ex, "Checksum verification failed for submission {SubmissionId}", input.SubmissionId);
        return Results.Json(new { error = "CHECKSUM_MISMATCH", status = "NOT_TESTED" }, statusCode: 503);
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        app.Logger.LogError(ex, "Analysis could not finish for submission {SubmissionId}", input.SubmissionId);
        return Results.Json(new { error = "ANALYSIS_UNAVAILABLE", status = "NOT_TESTED" }, statusCode: 503);
    }
    finally { File.Delete(path); }
});

app.MapGet("/reports/submission/{submissionId:long}", async (long submissionId, NpgsqlDataSource db, CancellationToken ct) =>
{
    await using var connection = await db.OpenConnectionAsync(ct);
    var report = await LoadReport(connection, submissionId, null, ct);
    return report is null ? Results.NotFound(new { error = "REPORT_NOT_FOUND" }) : Results.Ok(report);
});

app.MapPost("/reports/by-submissions", async (ReportLookup request, NpgsqlDataSource db, CancellationToken ct) =>
{
    if (request.SubmissionIds is null || request.SubmissionIds.Length > 100)
        return Results.BadRequest(new { error = "MAXIMUM_100_IDS" });
    if (request.SubmissionIds.Length == 0) return Results.Ok(Array.Empty<ReportDto>());
    await using var connection = await db.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("SELECT id,submission_id,assignment_id,status,errors,checked_at FROM build_reports WHERE submission_id = ANY(@ids)", connection);
    cmd.Parameters.AddWithValue("ids", request.SubmissionIds);
    var items = new List<ReportDto>();
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct)) items.Add(ReadReport(reader));
    return Results.Ok(items);
});

app.MapGet("/reports", async (string assignmentId, int? page, int? pageSize, NpgsqlDataSource db, CancellationToken ct) =>
{
    var p = Math.Max(1, page ?? 1);
    var size = Math.Clamp(pageSize ?? 20, 1, 100);
    await using var connection = await db.OpenConnectionAsync(ct);
    await using var count = new NpgsqlCommand("SELECT count(*) FROM build_reports WHERE assignment_id=@assignment", connection);
    count.Parameters.AddWithValue("assignment", assignmentId);
    var total = Convert.ToInt64(await count.ExecuteScalarAsync(ct));
    await using var cmd = new NpgsqlCommand("SELECT id,submission_id,assignment_id,status,errors,checked_at FROM build_reports WHERE assignment_id=@assignment ORDER BY checked_at DESC,id DESC LIMIT @limit OFFSET @offset", connection);
    cmd.Parameters.AddWithValue("assignment", assignmentId);
    cmd.Parameters.AddWithValue("limit", size);
    cmd.Parameters.AddWithValue("offset", (p - 1L) * size);
    var reports = new List<ReportDto>();
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct)) reports.Add(ReadReport(reader));
    return Results.Ok(new { items = reports, total, page = p, pageSize = size });
});

app.Run();

static async Task<ReportDto?> LoadReport(NpgsqlConnection connection, long submissionId, NpgsqlTransaction? tx, CancellationToken ct)
{
    await using var cmd = new NpgsqlCommand("SELECT id,submission_id,assignment_id,status,errors,checked_at FROM build_reports WHERE submission_id=@id", connection, tx);
    cmd.Parameters.AddWithValue("id", submissionId);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    return await reader.ReadAsync(ct) ? ReadReport(reader) : null;
}

static ReportDto ReadReport(NpgsqlDataReader reader) => new(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
    reader.GetString(3), JsonSerializer.Deserialize<List<ReportError>>(reader.GetString(4)) ?? [], reader.GetDateTime(5));

static async Task<DownloadResult> DownloadWithRetry(HttpClient client, long id, string path, CancellationToken ct)
{
    for (var attempt = 0; attempt < 3; attempt++)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var response = await client.GetAsync($"/submissions/{id}/file", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return DownloadResult.NotFound;
            if (!response.IsSuccessStatusCode)
            {
                if ((int)response.StatusCode < 500) return DownloadResult.Unavailable;
                throw new HttpRequestException($"Storage returned {response.StatusCode}");
            }
            var expected = response.Headers.TryGetValues("X-Artifact-SHA256", out var values) ? values.FirstOrDefault() : null;
            if (string.IsNullOrWhiteSpace(expected)) throw new HttpRequestException("Missing checksum header");
            await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
            await using (var output = File.Create(path))
            {
                var buffer = new byte[64 * 1024];
                long total = 0;
                int count;
                while ((count = await input.ReadAsync(buffer, timeout.Token)) > 0)
                {
                    total += count;
                    if (total > ArchiveLimits.MaxArchiveSize) throw new HttpRequestException("Archive exceeds allowed size");
                    await output.WriteAsync(buffer.AsMemory(0, count), timeout.Token);
                }
            }
            string hash;
            await using (var verify = File.OpenRead(path))
                hash = Convert.ToHexString(await SHA256.HashDataAsync(verify, timeout.Token)).ToLowerInvariant();
            if (!hash.Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new ChecksumException();
            return DownloadResult.Success;
        }
        catch (ChecksumException) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            if (attempt == 2) return DownloadResult.Unavailable;
            await Task.Delay(TimeSpan.FromMilliseconds(500 * (attempt + 1)), ct);
        }
    }
    return DownloadResult.Unavailable;
}

static List<ReportError> CheckArchive(string path)
{
    var errors = new List<ReportError>();
    try
    {
        using var archive = ZipFile.OpenRead(path);
        if (archive.Entries.Count == 0)
        {
            errors.Add(new("EMPTY_ARCHIVE", "Архив не содержит файлов"));
            return errors;
        }
        long uncompressed = 0;
        foreach (var entry in archive.Entries)
        {
            if (entry.Length > ArchiveLimits.MaxUncompressedSize - uncompressed)
            {
                errors.Add(new("ARCHIVE_LIMIT_EXCEEDED", "Архив содержит слишком много данных после распаковки"));
                return errors;
            }
            uncompressed += entry.Length;
        }
        if (archive.Entries.Count > ArchiveLimits.MaxEntries)
        {
            errors.Add(new("ARCHIVE_LIMIT_EXCEEDED", "Архив содержит слишком много файлов"));
            return errors;
        }
        var files = archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
        if (files.Count == 0)
            errors.Add(new("EMPTY_ARCHIVE", "В архиве нет файлов"));
        if (!files.Any(e => e.Name.Equals("README.md", StringComparison.OrdinalIgnoreCase)))
            errors.Add(new("README_MISSING", "Не найден README.md"));
        if (!files.Any(e => e.Name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)))
            errors.Add(new("PROJECT_FILE_MISSING", "Не найден файл .csproj"));
        var sources = files.Where(e => e.Name.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)).ToList();
        if (sources.Count == 0)
            errors.Add(new("CS_FILES_MISSING", "Не найдены файлы .cs"));
        foreach (var file in sources)
        {
            if (file.Length == 0)
            {
                errors.Add(new("EMPTY_CS_FILE", $"Пустой файл: {file.FullName}"));
                continue;
            }
            using var reader = new StreamReader(file.Open());
            var hasText = false;
            var chars = new char[4096];
            int read;
            while ((read = reader.Read(chars, 0, chars.Length)) > 0)
                if (chars.AsSpan(0, read).ToArray().Any(c => !char.IsWhiteSpace(c))) { hasText = true; break; }
            if (!hasText) errors.Add(new("EMPTY_CS_FILE", $"Файл без содержимого: {file.FullName}"));
        }
    }
    catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
    {
        return [new("INVALID_ARCHIVE", "Не удалось прочитать ZIP-архив")];
    }
    return errors;
}

public record AnalyzeRequest(long SubmissionId, string AssignmentId);
public record ReportLookup(long[] SubmissionIds);
public record ReportError(string Code, string Message);
public record ReportDto(long Id, long SubmissionId, string AssignmentId, string Status,
    List<ReportError> Errors, DateTime CheckedAt);
public enum DownloadResult { Success, NotFound, Unavailable }
public sealed class ChecksumException : Exception { }

public static class ArchiveLimits
{
    public const long MaxArchiveSize = 10L * 1024 * 1024;
    public const long MaxUncompressedSize = 100L * 1024 * 1024;
    public const int MaxEntries = 2000;
}
