using System.Security.Cryptography;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

const long maxFileSize = 10L * 1024 * 1024;
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = maxFileSize + 1024 * 1024;
});
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = maxFileSize + 1024 * 1024);
builder.Services.AddSingleton(NpgsqlDataSource.Create(builder.Configuration.GetConnectionString("Storage")
    ?? throw new InvalidOperationException("Storage connection string is missing")));
var endpoint = builder.Configuration["Minio:Endpoint"] ?? throw new InvalidOperationException("MinIO endpoint missing");
var bucket = builder.Configuration["Minio:Bucket"] ?? "submissions";
builder.Services.AddSingleton<IAmazonS3>(_ => new AmazonS3Client(
    new BasicAWSCredentials(builder.Configuration["Minio:AccessKey"], builder.Configuration["Minio:SecretKey"]),
    new AmazonS3Config { ServiceURL = endpoint, ForcePathStyle = true, AuthenticationRegion = "us-east-1" }));
var app = builder.Build();
app.UseSwagger();
app.UseSwaggerUI();

await using (var connection = await app.Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync())
await using (var create = new NpgsqlCommand("""
    CREATE TABLE IF NOT EXISTS submissions (
      id BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
      student_id TEXT NOT NULL,
      first_name TEXT NOT NULL,
      last_name TEXT NOT NULL,
      assignment_id TEXT NOT NULL,
      original_filename TEXT NOT NULL,
      object_key TEXT NOT NULL UNIQUE,
      file_size BIGINT NOT NULL,
      checksum TEXT NOT NULL,
      idempotency_key TEXT NOT NULL UNIQUE,
      created_at TIMESTAMPTZ NOT NULL DEFAULT now()
    );
    CREATE INDEX IF NOT EXISTS idx_submissions_student ON submissions(student_id);
    CREATE INDEX IF NOT EXISTS idx_submissions_assignment ON submissions(assignment_id);
    """, connection))
{
    await create.ExecuteNonQueryAsync();
}

app.MapPost("/submissions", async (
    HttpContext context,
    [FromForm] string studentId,
    [FromForm] string firstName,
    [FromForm] string lastName,
    [FromForm] string assignmentId,
    IFormFile file,
    NpgsqlDataSource db,
    IAmazonS3 s3,
    CancellationToken ct) =>
{
    var key = context.Request.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key) || key.Length > 200)
        return Results.BadRequest(new { error = "INVALID_IDEMPOTENCY_KEY" });
    if (new[] { studentId, firstName, lastName, assignmentId }.Any(string.IsNullOrWhiteSpace))
        return Results.BadRequest(new { error = "MISSING_FIELDS" });
    if (!file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        return Results.Json(new { error = "ZIP_REQUIRED" }, statusCode: 415);
    if (file.Length <= 0 || file.Length > maxFileSize)
        return Results.Json(new { error = "FILE_SIZE_INVALID", maximumBytes = maxFileSize }, statusCode: 413);

    var path = Path.GetTempFileName();
    try
    {
        await using (var output = File.Create(path))
            await file.CopyToAsync(output, ct);
        var fileInfo = new FileInfo(path);
        if (fileInfo.Length > maxFileSize)
            return Results.Json(new { error = "FILE_SIZE_INVALID" }, statusCode: 413);
        string checksum;
        await using (var input = File.OpenRead(path))
            checksum = Convert.ToHexString(await SHA256.HashDataAsync(input, ct)).ToLowerInvariant();

        await using var connection = await db.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@key, 0))", connection, tx))
        {
            lockCmd.Parameters.AddWithValue("key", key);
            await lockCmd.ExecuteNonQueryAsync(ct);
        }
        await using (var existing = new NpgsqlCommand("SELECT id, checksum, student_id, assignment_id FROM submissions WHERE idempotency_key=@key", connection, tx))
        {
            existing.Parameters.AddWithValue("key", key);
            await using var reader = await existing.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                var id = reader.GetInt64(0);
                var same = reader.GetString(1) == checksum && reader.GetString(2) == studentId && reader.GetString(3) == assignmentId;
                await reader.CloseAsync();
                await tx.CommitAsync(ct);
                return same
                    ? Results.Ok(new { submissionId = id, replayed = true })
                    : Results.Conflict(new { error = "IDEMPOTENCY_KEY_REUSED_WITH_DIFFERENT_DATA" });
            }
        }

        var objectKey = $"submissions/{Guid.NewGuid():N}.zip";
        try
        {
            await using (var input = File.OpenRead(path))
            {
                await s3.PutObjectAsync(new PutObjectRequest
                {
                    BucketName = bucket,
                    Key = objectKey,
                    InputStream = input,
                    ContentType = "application/zip",
                    AutoCloseStream = false
                }, ct);
            }
            long id;
            await using (var insert = new NpgsqlCommand("""
                INSERT INTO submissions(student_id,first_name,last_name,assignment_id,original_filename,object_key,file_size,checksum,idempotency_key)
                VALUES (@student,@first,@last,@assignment,@filename,@object,@size,@checksum,@key)
                RETURNING id
                """, connection, tx))
            {
                insert.Parameters.AddWithValue("student", studentId);
                insert.Parameters.AddWithValue("first", firstName);
                insert.Parameters.AddWithValue("last", lastName);
                insert.Parameters.AddWithValue("assignment", assignmentId);
                insert.Parameters.AddWithValue("filename", Path.GetFileName(file.FileName));
                insert.Parameters.AddWithValue("object", objectKey);
                insert.Parameters.AddWithValue("size", fileInfo.Length);
                insert.Parameters.AddWithValue("checksum", checksum);
                insert.Parameters.AddWithValue("key", key);
                id = (long)(await insert.ExecuteScalarAsync(ct) ?? throw new InvalidOperationException("No ID returned"));
            }
            await tx.CommitAsync(ct);
            return Results.Created($"/submissions/{id}", new { submissionId = id, replayed = false });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            try { await tx.RollbackAsync(CancellationToken.None); } catch { }
            try { await s3.DeleteObjectAsync(bucket, objectKey, CancellationToken.None); } catch (Exception deletionError)
            {
                app.Logger.LogError(deletionError, "Failed to remove orphaned MinIO object {ObjectKey}", objectKey);
            }
            app.Logger.LogError(ex, "Failed to create submission");
            return Results.Problem("Could not save submission", statusCode: 503);
        }
    }
    finally { File.Delete(path); }
}).DisableAntiforgery();

app.MapGet("/submissions/{submissionId:long}", async (long submissionId, NpgsqlDataSource db, CancellationToken ct) =>
{
    await using var connection = await db.OpenConnectionAsync(ct);
    var submission = await FindSubmission(connection, submissionId, ct);
    return submission is null ? Results.NotFound(new { error = "SUBMISSION_NOT_FOUND" }) : Results.Ok(submission);
});

app.MapGet("/submissions/{submissionId:long}/file", async (long submissionId, HttpContext context, NpgsqlDataSource db, IAmazonS3 s3, CancellationToken ct) =>
{
    await using var connection = await db.OpenConnectionAsync(ct);
    await using var cmd = new NpgsqlCommand("SELECT original_filename,object_key,checksum FROM submissions WHERE id=@submissionId", connection);
    cmd.Parameters.AddWithValue("submissionId", submissionId);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    if (!await reader.ReadAsync(ct)) return Results.NotFound(new { error = "SUBMISSION_NOT_FOUND" });
    var fileName = reader.GetString(0);
    var objectKey = reader.GetString(1);
    var checksum = reader.GetString(2);
    context.Response.Headers["X-Artifact-SHA256"] = checksum;
    return Results.Stream(async output =>
    {
        using var response = await s3.GetObjectAsync(bucket, objectKey, context.RequestAborted);
        await response.ResponseStream.CopyToAsync(output, context.RequestAborted);
    }, "application/zip", fileDownloadName: fileName);
});

app.MapGet("/submissions", async (string? studentId, string? assignmentId, int? page, int? pageSize, NpgsqlDataSource db, CancellationToken ct) =>
{
    var p = Math.Max(1, page ?? 1);
    var size = Math.Clamp(pageSize ?? 20, 1, 100);
    if (studentId is null && assignmentId is null)
        return Results.BadRequest(new { error = "FILTER_REQUIRED" });
    var conditions = new List<string>();
    if (studentId is not null) conditions.Add("student_id=@student");
    if (assignmentId is not null) conditions.Add("assignment_id=@assignment");
    var where = string.Join(" AND ", conditions);
    await using var connection = await db.OpenConnectionAsync(ct);
    await using var countCmd = new NpgsqlCommand($"SELECT count(*) FROM submissions WHERE {where}", connection);
    AddFilters(countCmd, studentId, assignmentId);
    var total = Convert.ToInt64(await countCmd.ExecuteScalarAsync(ct));
    await using var cmd = new NpgsqlCommand($"SELECT id,student_id,first_name,last_name,assignment_id,original_filename,file_size,created_at FROM submissions WHERE {where} ORDER BY created_at DESC, id DESC LIMIT @limit OFFSET @offset", connection);
    AddFilters(cmd, studentId, assignmentId);
    cmd.Parameters.AddWithValue("limit", size);
    cmd.Parameters.AddWithValue("offset", (p - 1L) * size);
    var items = new List<SubmissionDto>();
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    while (await reader.ReadAsync(ct)) items.Add(MapSubmission(reader));
    return Results.Ok(new { items, total, page = p, pageSize = size });
});

app.Run();

static void AddFilters(NpgsqlCommand command, string? studentId, string? assignmentId)
{
    if (studentId is not null) command.Parameters.AddWithValue("student", studentId);
    if (assignmentId is not null) command.Parameters.AddWithValue("assignment", assignmentId);
}

static async Task<SubmissionDto?> FindSubmission(NpgsqlConnection connection, long id, CancellationToken ct)
{
    await using var cmd = new NpgsqlCommand("SELECT id,student_id,first_name,last_name,assignment_id,original_filename,file_size,created_at FROM submissions WHERE id=@id", connection);
    cmd.Parameters.AddWithValue("id", id);
    await using var reader = await cmd.ExecuteReaderAsync(ct);
    return await reader.ReadAsync(ct) ? MapSubmission(reader) : null;
}

static SubmissionDto MapSubmission(NpgsqlDataReader reader) => new(
    reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
    reader.GetString(4), reader.GetString(5), reader.GetInt64(6), reader.GetDateTime(7));

public record SubmissionDto(long Id, string StudentId, string FirstName, string LastName,
    string AssignmentId, string OriginalFilename, long FileSize, DateTime CreatedAt);
