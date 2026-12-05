using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text;
using Microsoft.AspNetCore.Mvc;

const long maxArchiveSize = 10L * 1024 * 1024;
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
    options.MultipartBodyLengthLimit = maxArchiveSize + 1024 * 1024);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = maxArchiveSize + 1024 * 1024);
builder.Services.AddHttpClient("storage", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["Services:Storage"] ?? "http://storage:8080");
    client.Timeout = TimeSpan.FromSeconds(45);
});
builder.Services.AddHttpClient("analysis", client =>
{
    client.BaseAddress = new Uri(builder.Configuration["Services:Analysis"] ?? "http://analysis:8080");
    client.Timeout = TimeSpan.FromSeconds(50);
});
var app = builder.Build();
app.UseSwagger();
app.UseSwaggerUI();

app.MapPost("/student/submissions", async (
    HttpContext context,
    [FromForm] string studentId,
    [FromForm] string firstName,
    [FromForm] string lastName,
    [FromForm] string assignmentId,
    IFormFile file,
    IHttpClientFactory clients,
    CancellationToken ct) =>
{
    if (new[] { studentId, firstName, lastName, assignmentId }.Any(string.IsNullOrWhiteSpace))
        return Results.BadRequest(new { error = "MISSING_FIELDS" });
    if (!file.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        return Results.Json(new { error = "ZIP_REQUIRED" }, statusCode: 415);
    if (file.Length <= 0 || file.Length > maxArchiveSize)
        return Results.Json(new { error = "FILE_SIZE_INVALID", maximumBytes = maxArchiveSize }, statusCode: 413);
    var key = context.Request.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrWhiteSpace(key)) key = Guid.NewGuid().ToString("N");
    if (key.Length > 200) return Results.BadRequest(new { error = "INVALID_IDEMPOTENCY_KEY" });
    context.Response.Headers["Idempotency-Key"] = key;
    long submissionId = 0;
    for (var attempt = 0; attempt < 3; attempt++)
    {
        try
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(studentId), "studentId");
            form.Add(new StringContent(firstName), "firstName");
            form.Add(new StringContent(lastName), "lastName");
            form.Add(new StringContent(assignmentId), "assignmentId");
            using var content = new StreamContent(file.OpenReadStream());
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/zip");
            form.Add(content, "file", file.FileName);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/submissions") { Content = form };
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key);
            using var response = await clients.CreateClient("storage").SendAsync(request, ct);
            if ((int)response.StatusCode is >= 400 and < 500)
                return Results.Json(new { error = await response.Content.ReadAsStringAsync(ct) }, statusCode: (int)response.StatusCode);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException($"Storage error: {response.StatusCode}");
            var saved = await response.Content.ReadFromJsonAsync<SubmissionCreated>(cancellationToken: ct);
            submissionId = saved?.SubmissionId ?? 0;
            if (submissionId <= 0) throw new HttpRequestException("Storage returned invalid submission ID");
            break;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            if (attempt == 2)
                return Results.Json(new { error = "STORAGE_UNAVAILABLE", idempotencyKey = key }, statusCode: 503);
            await Task.Delay(TimeSpan.FromMilliseconds(500 * (attempt + 1)), ct);
        }
    }
    try
    {
        using var response = await clients.CreateClient("analysis").PostAsJsonAsync("/analyze", new { submissionId, assignmentId }, ct);
        if (response.IsSuccessStatusCode)
        {
            var report = await response.Content.ReadFromJsonAsync<ReportDto>(cancellationToken: ct);
            if (report is not null)
                return Results.Created($"/student/submissions/{submissionId}", new
                {
                    submissionId, status = report.Status, reportId = report.Id
                });
        }
        var reason = response.StatusCode == HttpStatusCode.ServiceUnavailable
            ? "ANALYSIS_UNAVAILABLE" : "ANALYSIS_NOT_COMPLETED";
        return Results.Json(new { submissionId, status = "NOT_TESTED", warning = reason }, statusCode: 202);
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
    {
        if (ct.IsCancellationRequested) throw;
        return Results.Json(new { submissionId, status = "NOT_TESTED", warning = "ANALYSIS_UNAVAILABLE" }, statusCode: 202);
    }
}).DisableAntiforgery()
.WithSummary("Загрузить новую посылку")
.WithDescription("Принимает ZIP до 10 МиБ, данные студента и номер задания. Идемпотентность обеспечивается заголовком Idempotency-Key; при недоступности Analysis сохранённая посылка получает NOT_TESTED.")
.Produces(StatusCodes.Status201Created)
.Produces(StatusCodes.Status202Accepted)
.Produces(StatusCodes.Status400BadRequest)
.Produces(StatusCodes.Status409Conflict)
.Produces(StatusCodes.Status413PayloadTooLarge)
.Produces(StatusCodes.Status415UnsupportedMediaType)
.Produces(StatusCodes.Status503ServiceUnavailable);

app.MapGet("/student/submissions", async (string studentId, int? page, int? pageSize, IHttpClientFactory clients, CancellationToken ct) =>
{
    var uri = $"/submissions?studentId={Uri.EscapeDataString(studentId)}&page={page ?? 1}&pageSize={pageSize ?? 20}";
    return await ProxyJson(clients.CreateClient("storage"), uri, ct);
})
.WithSummary("Список посылок студента по studentId")
.WithDescription("Фильтр по идентификатору студента: studentId. ")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound)
.Produces(StatusCodes.Status503ServiceUnavailable);

app.MapGet("/student/submissions/{submissionId:long}", async (long submissionId, IHttpClientFactory clients, CancellationToken ct) =>
    await CombineSubmission(submissionId, clients, includeFullReport: false, ct))
.WithSummary("Информация о посылке и краткий статус")
.WithDescription("Номер посылки: submissionId. ")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound)
.Produces(StatusCodes.Status503ServiceUnavailable);

app.MapGet("/student/submissions/{submissionId:long}/report", async (long submissionId, IHttpClientFactory clients, CancellationToken ct) =>
{
    try
    {
        using var response = await clients.CreateClient("analysis").GetAsync($"/reports/submission/{submissionId}", ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return Results.NotFound(new { error = "REPORT_NOT_FOUND" });
        if (!response.IsSuccessStatusCode)
            return Results.Problem("Analysis unavailable", statusCode: 503);
        return Results.Content(await response.Content.ReadAsStringAsync(ct), "application/json");
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        if (ct.IsCancellationRequested) throw;
        return Results.Problem("Analysis unavailable", statusCode: 503);
    }
})
.WithSummary("Полный отчёт посылки")
.WithDescription("Номер посылки: submissionId. ")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound)
.Produces(StatusCodes.Status503ServiceUnavailable);

app.MapGet("/student/submissions/{submissionId:long}/file", async (long submissionId, IHttpClientFactory clients, CancellationToken ct) =>
    await ProxyFile(submissionId, clients, ct))
.WithSummary("Скачать архив посылки")
.WithDescription("Номер посылки: submissionId. ")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound)
.Produces(StatusCodes.Status503ServiceUnavailable);

app.MapGet("/teacher/submissions/{submissionId:long}", async (long submissionId, IHttpClientFactory clients, CancellationToken ct) =>
    await CombineSubmission(submissionId, clients, includeFullReport: true, ct))
.WithSummary("Подробные сведения о посылке для преподавателя")
.WithDescription("Номер посылки: submissionId. ")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound)
.Produces(StatusCodes.Status503ServiceUnavailable);

app.MapGet("/teacher/submissions/{submissionId:long}/file", async (long submissionId, IHttpClientFactory clients, CancellationToken ct) =>
    await ProxyFile(submissionId, clients, ct))
.WithSummary("Скачать архив посылки для преподавателя")
.WithDescription("Номер посылки: submissionId. ")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound)
.Produces(StatusCodes.Status503ServiceUnavailable);

app.MapGet("/teacher/assignments/{assignmentId}/reports", async (string assignmentId, int? page, int? pageSize, IHttpClientFactory clients, CancellationToken ct) =>
{
    var p = Math.Max(1, page ?? 1);
    var size = Math.Clamp(pageSize ?? 20, 1, 100);
    PagedResult<SubmissionDto>? submissions;
    try
    {
        submissions = await clients.CreateClient("storage").GetFromJsonAsync<PagedResult<SubmissionDto>>(
            $"/submissions?assignmentId={Uri.EscapeDataString(assignmentId)}&page={p}&pageSize={size}", ct);
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
    {
        if (ct.IsCancellationRequested) throw;
        return Results.Problem("Storage unavailable", statusCode: 503);
    }
    if (submissions is null) return Results.Problem("Invalid Storage response", statusCode: 502);
    var entries = submissions.Items ?? [];
    var reports = new Dictionary<long, ReportDto>();
    var available = true;
    if (entries.Count > 0)
    {
        try
        {
            using var response = await clients.CreateClient("analysis").PostAsJsonAsync("/reports/by-submissions",
                new { submissionIds = entries.Select(x => x.Id).ToArray() }, ct);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException("Analysis reports unavailable");
            var data = await response.Content.ReadFromJsonAsync<List<ReportDto>>(cancellationToken: ct);
            reports = (data ?? []).ToDictionary(x => x.SubmissionId);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            if (ct.IsCancellationRequested) throw;
            available = false;
        }
    }
    var items = entries.Select(x => new
    {
        submission = x,
        status = available ? (reports.TryGetValue(x.Id, out var report) ? report.Status : "NOT_TESTED") : "UNKNOWN",
        report = available && reports.TryGetValue(x.Id, out var full) ? full : null
    }).ToArray();
    return Results.Ok(new { items, submissions.Total, page = p, pageSize = size,
        warning = available ? (string?)null : "ANALYSIS_UNAVAILABLE" });
})
.WithSummary("Все посылки и отчёты по заданию")
.WithDescription("Номер задания: assignmentId. ")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound)
.Produces(StatusCodes.Status503ServiceUnavailable);


// Separate per-student summary. Paginates AFTER selecting each student's most recent successful submission.
// This must scan all submissions, not just one page: otherwise older successful attempts can be missed.
app.MapGet("/teacher/assignments/{assignmentId}/students/successful", async (
    string assignmentId, int? page, int? pageSize, IHttpClientFactory clients, CancellationToken ct) =>
{
    var currentPage = Math.Max(1, page ?? 1);
    var size = Math.Clamp(pageSize ?? 20, 1, 100);
    var storage = clients.CreateClient("storage");
    var analysis = clients.CreateClient("analysis");
    var successfulByStudent = new Dictionary<string, (SubmissionDto Submission, ReportDto Report)>(StringComparer.Ordinal);
    const int batchSize = 100;
    long offset = 0;
    long totalSubmissions;
    try
    {
        do
        {
            var batchPage = (int)(offset / batchSize) + 1;
            using var storageResponse = await storage.GetAsync(
                $"/submissions?assignmentId={Uri.EscapeDataString(assignmentId)}&page={batchPage}&pageSize={batchSize}", ct);
            if (!storageResponse.IsSuccessStatusCode)
                return Results.Json(new { error = "STORAGE_UNAVAILABLE" }, statusCode: 503);
            var batch = await storageResponse.Content.ReadFromJsonAsync<PagedResult<SubmissionDto>>(cancellationToken: ct);
            if (batch?.Items is null)
                return Results.Json(new { error = "INVALID_STORAGE_RESPONSE" }, statusCode: 502);
            totalSubmissions = batch.Total;
            if (batch.Items.Count == 0) break;

            using var analysisResponse = await analysis.PostAsJsonAsync("/reports/by-submissions",
                new { submissionIds = batch.Items.Select(x => x.Id).ToArray() }, ct);
            if (!analysisResponse.IsSuccessStatusCode)
                return Results.Json(new { error = "ANALYSIS_UNAVAILABLE" }, statusCode: 503);
            var reports = await analysisResponse.Content.ReadFromJsonAsync<List<ReportDto>>(cancellationToken: ct);
            if (reports is null)
                return Results.Json(new { error = "INVALID_ANALYSIS_RESPONSE" }, statusCode: 502);
            var successful = reports.Where(r => r.Status == "OK")
                .ToDictionary(r => r.SubmissionId);
            foreach (var submission in batch.Items)
            {
                if (!successful.TryGetValue(submission.Id, out var report)) continue;
                if (!successfulByStudent.TryGetValue(submission.StudentId, out var previous) ||
                    submission.CreatedAt > previous.Submission.CreatedAt ||
                    (submission.CreatedAt == previous.Submission.CreatedAt && submission.Id > previous.Submission.Id))
                    successfulByStudent[submission.StudentId] = (submission, report);
            }
            offset += batch.Items.Count;
        } while (offset < totalSubmissions);
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
    {
        if (ct.IsCancellationRequested) throw;
        return Results.Json(new { error = "SUMMARY_UNAVAILABLE" }, statusCode: 503);
    }
    var selected = successfulByStudent.Values
        .OrderBy(x => x.Submission.LastName, StringComparer.OrdinalIgnoreCase)
        .ThenBy(x => x.Submission.FirstName, StringComparer.OrdinalIgnoreCase)
        .ThenBy(x => x.Submission.StudentId, StringComparer.Ordinal)
        .Skip((int)Math.Min(int.MaxValue, (currentPage - 1L) * size))
        .Take(size)
        .Select(x => new
        {
            studentId = x.Submission.StudentId,
            firstName = x.Submission.FirstName,
            lastName = x.Submission.LastName,
            lastSuccessfulSubmission = x.Submission,
            report = x.Report
        }).ToArray();
    return Results.Ok(new { items = selected, total = successfulByStudent.Count,
        page = currentPage, pageSize = size });
})
.WithSummary("Последняя успешная посылка каждого студента")
.WithDescription("Возвращает только студентов, имеющих хотя бы одну посылку со статусом OK по данному заданию. Выбирает последнюю успешную по времени сдачи; пагинация применяется к студентам после обработки всех посылок.")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status502BadGateway)
.Produces(StatusCodes.Status503ServiceUnavailable);

app.MapGet("/teacher/submissions/{submissionId:long}/view", async (long submissionId, IHttpClientFactory clients, CancellationToken ct) =>
{
    SubmissionDto? submission;
    try
    {
        using var result = await clients.CreateClient("storage").GetAsync($"/submissions/{submissionId}", ct);
        if (result.StatusCode == HttpStatusCode.NotFound) return Results.NotFound("Посылка не найдена");
        if (!result.IsSuccessStatusCode) return Results.Problem("Storage unavailable", statusCode: 503);
        submission = await result.Content.ReadFromJsonAsync<SubmissionDto>(cancellationToken: ct);
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
    {
        if (ct.IsCancellationRequested) throw;
        return Results.Problem("Storage unavailable", statusCode: 503);
    }
    if (submission is null) return Results.Problem("Storage response invalid", statusCode: 502);
    ReportDto? report = null;
    var status = "NOT_TESTED";
    try
    {
        using var result = await clients.CreateClient("analysis").GetAsync($"/reports/submission/{submissionId}", ct);
        if (result.IsSuccessStatusCode)
        {
            report = await result.Content.ReadFromJsonAsync<ReportDto>(cancellationToken: ct);
            status = report?.Status ?? "UNKNOWN";
        }
        else if (result.StatusCode != HttpStatusCode.NotFound) status = "UNKNOWN";
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
    {
        if (ct.IsCancellationRequested) throw;
        status = "UNKNOWN";
    }
    Func<string, string> safe = value => WebUtility.HtmlEncode(value) ?? string.Empty;
    var html = new StringBuilder();
    html.Append("<!doctype html><html lang='ru'><head><meta charset='utf-8'><meta name='viewport' content='width=device-width,initial-scale=1'>");
    html.Append("<title>ВышBuild — отчёт</title><style>body{font:16px system-ui,sans-serif;max-width:820px;margin:48px auto;padding:0 20px;background:#f7f9fc;color:#1c2534}main{background:white;padding:32px;border-radius:14px;box-shadow:0 4px 18px #0001}h1{margin:0 0 10px}h2{margin-top:30px}.muted{color:#64748b}.status{font-weight:700;border-radius:8px;padding:7px 12px;background:#e2e8f0;display:inline-block}.OK{background:#d9f5e5;color:#12683b}.FAILED{background:#ffe2e2;color:#982a2a}li{margin:12px 0}code{background:#eef2f6;padding:2px 5px;border-radius:3px}</style></head><body><main>");
    html.Append($"<p class='muted'>ВышBuild / отчёт проверки</p><h1>Посылка №{submission.Id}</h1>");
    html.Append($"<p><span class='status {safe(status)}'>{safe(status)}</span></p>");
    html.Append($"<p><b>Студент:</b> {safe(submission.FirstName)} {safe(submission.LastName)} (ID {safe(submission.StudentId)})</p>");
    html.Append($"<p><b>Задание:</b> {safe(submission.AssignmentId)} &nbsp; <b>Архив:</b> {safe(submission.OriginalFilename)}</p>");
    html.Append($"<p><b>Сдано:</b> {submission.CreatedAt:yyyy-MM-dd HH:mm:ss} UTC</p>");
    html.Append("<h2>Результаты анализа</h2>");
    if (report is null) html.Append("<p class='muted'>Отчёт отсутствует или сервис анализа временно недоступен.</p>");
    else if (report.Errors.Count == 0) html.Append("<p>Все структурные проверки пройдены.</p>");
    else
    {
        html.Append("<ul>");
        foreach (var error in report.Errors)
            html.Append($"<li><code>{safe(error.Code)}</code> — {safe(error.Message)}</li>");
        html.Append("</ul>");
    }
    html.Append("</main></body></html>");
    return Results.Content(html.ToString(), "text/html; charset=utf-8");
})
.WithSummary("HTML-страница отчёта посылки")
.WithDescription("Номер посылки: submissionId. ")
.Produces(StatusCodes.Status200OK)
.Produces(StatusCodes.Status404NotFound)
.Produces(StatusCodes.Status503ServiceUnavailable);

app.Run();

static async Task<IResult> ProxyJson(HttpClient client, string uri, CancellationToken ct)
{
    try
    {
        using var response = await client.GetAsync(uri, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return Results.NotFound(new { error = "NOT_FOUND" });
        if (!response.IsSuccessStatusCode) return Results.Problem("Storage unavailable", statusCode: 503);
        return Results.Content(await response.Content.ReadAsStringAsync(ct), "application/json");
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        if (ct.IsCancellationRequested) throw;
        return Results.Problem("Storage unavailable", statusCode: 503);
    }
}

static async Task<IResult> ProxyFile(long id, IHttpClientFactory clients, CancellationToken ct)
{
    try
    {
        var response = await clients.CreateClient("storage").GetAsync($"/submissions/{id}/file",
            HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            return Results.NotFound(new { error = "SUBMISSION_NOT_FOUND" });
        }
        if (!response.IsSuccessStatusCode)
        {
            response.Dispose();
            return Results.Problem("Storage unavailable", statusCode: 503);
        }
        var filename = response.Content.Headers.ContentDisposition?.FileNameStar
            ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? $"submission-{id}.zip";
        filename = Path.GetFileName(filename.Replace('\\', '/'));
        return Results.Stream(async output =>
        {
            using (response)
            await using (var input = await response.Content.ReadAsStreamAsync())
                await input.CopyToAsync(output);
        }, "application/zip", fileDownloadName: filename);
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        if (ct.IsCancellationRequested) throw;
        return Results.Problem("Storage unavailable", statusCode: 503);
    }
}

static async Task<IResult> CombineSubmission(long id, IHttpClientFactory clients, bool includeFullReport, CancellationToken ct)
{
    SubmissionDto? submission;
    try
    {
        using var storeResponse = await clients.CreateClient("storage").GetAsync($"/submissions/{id}", ct);
        if (storeResponse.StatusCode == HttpStatusCode.NotFound)
            return Results.NotFound(new { error = "SUBMISSION_NOT_FOUND" });
        if (!storeResponse.IsSuccessStatusCode) return Results.Problem("Storage unavailable", statusCode: 503);
        submission = await storeResponse.Content.ReadFromJsonAsync<SubmissionDto>(cancellationToken: ct);
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
    {
        if (ct.IsCancellationRequested) throw;
        return Results.Problem("Storage unavailable", statusCode: 503);
    }
    if (submission is null) return Results.Problem("Invalid Storage response", statusCode: 502);
    try
    {
        using var reportResponse = await clients.CreateClient("analysis").GetAsync($"/reports/submission/{id}", ct);
        if (reportResponse.StatusCode == HttpStatusCode.NotFound)
            return Results.Ok(new { submission, status = "NOT_TESTED", reportId = (long?)null });
        if (!reportResponse.IsSuccessStatusCode)
            return Results.Ok(new { submission, status = "UNKNOWN", warning = "ANALYSIS_UNAVAILABLE" });
        var report = await reportResponse.Content.ReadFromJsonAsync<ReportDto>(cancellationToken: ct);
        if (report is null) return Results.Ok(new { submission, status = "UNKNOWN" });
        return includeFullReport
            ? Results.Ok(new { submission, status = report.Status, reportId = report.Id, report = (object?)report })
            : Results.Ok(new { submission, status = report.Status, reportId = report.Id });
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
    {
        if (ct.IsCancellationRequested) throw;
        return Results.Ok(new { submission, status = "UNKNOWN", warning = "ANALYSIS_UNAVAILABLE" });
    }
}

public record SubmissionCreated(long SubmissionId, bool Replayed);
public record SubmissionDto(long Id, string StudentId, string FirstName, string LastName,
    string AssignmentId, string OriginalFilename, long FileSize, DateTime CreatedAt);
public record ReportError(string Code, string Message);
public record ReportDto(long Id, long SubmissionId, string AssignmentId, string Status,
    List<ReportError> Errors, DateTime CheckedAt);
public record PagedResult<T>(List<T> Items, long Total, int Page, int PageSize);
