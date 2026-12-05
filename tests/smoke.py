import io
import json
import os
import sys
import uuid
import zipfile
from urllib.error import HTTPError
from urllib.request import Request, urlopen

BASE = os.environ.get("VYSHBUILD_URL", "http://localhost:8080")


def req(method, path, payload=None, headers=None):
    headers = headers or {}
    try:
        with urlopen(Request(BASE + path, data=payload, headers=headers, method=method), timeout=70) as response:
            data = response.read()
            return response.status, (json.loads(data) if response.headers.get("Content-Type", "").startswith("application/json") else data)
    except HTTPError as error:
        data = error.read()
        try:
            data = json.loads(data)
        except ValueError:
            pass
        return error.code, data


def make_zip(readme=True, csproj_count=1, empty_cs=False):
    stream = io.BytesIO()
    with zipfile.ZipFile(stream, "w") as z:
        z.writestr("src/Program.cs", "" if empty_cs else "Console.WriteLine(42);")
        for i in range(csproj_count):
            z.writestr(f"src/Project{i}.csproj", '<Project Sdk="Microsoft.NET.Sdk" />')
        if readme:
            z.writestr("README.md", "Submission")
    return stream.getvalue()


def upload(blob, key, student="15"):
    boundary = "----vyshbuild" + uuid.uuid4().hex
    form = bytearray()
    fields = {"studentId": student, "firstName": "Test", "lastName": "Student", "assignmentId": "3"}
    for name, value in fields.items():
        form.extend(f"--{boundary}\r\nContent-Disposition: form-data; name=\"{name}\"\r\n\r\n{value}\r\n".encode())
    form.extend(f"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"submission.zip\"\r\nContent-Type: application/zip\r\n\r\n".encode())
    form.extend(blob)
    form.extend(f"\r\n--{boundary}--\r\n".encode())
    return req("POST", "/student/submissions", bytes(form),
               {"Content-Type": f"multipart/form-data; boundary={boundary}", "Idempotency-Key": key})


def check(condition, label):
    if not condition:
        raise AssertionError(label)
    print("PASS", label)


valid = make_zip(csproj_count=2)
key = uuid.uuid4().hex
status, result = upload(valid, key)
check(status == 201 and result["status"] == "OK", "valid archive with two csproj")
submission_id = result["submissionId"]
status2, replay = upload(valid, key)
check(status2 == 201 and replay["submissionId"] == submission_id, "idempotency retry")
status, data = req("GET", f"/student/submissions/{submission_id}")
check(status == 200 and data["status"] == "OK", "student status")
status, data = req("GET", f"/student/submissions/{submission_id}/report")
check(status == 200 and data["status"] == "OK", "detailed report")
status, data = req("GET", f"/student/submissions/{submission_id}/file")
check(status == 200 and data == valid, "downloaded archive matches")
status, data = req("GET", "/student/submissions?studentId=15")
check(status == 200 and any(item["id"] == submission_id for item in data["items"]), "student list")
status, data = req("GET", "/teacher/assignments/3/reports?page=1&pageSize=20")
check(status == 200 and any(item["submission"]["id"] == submission_id for item in data["items"]), "teacher summary")
status, failed = upload(make_zip(readme=False, empty_cs=True), uuid.uuid4().hex)
check(status == 201 and failed["status"] == "FAILED", "failed structural checks")
status, report = req("GET", f"/student/submissions/{failed['submissionId']}/report")
codes = {error["code"] for error in report["errors"]}
check({"README_MISSING", "EMPTY_CS_FILE"}.issubset(codes), "multiple errors in one report")
status, invalid = upload(b"not really a zip archive", uuid.uuid4().hex)
check(status == 201 and invalid["status"] == "FAILED", "invalid ZIP produces failed report")
status, invalid_report = req("GET", f"/student/submissions/{invalid['submissionId']}/report")
check(status == 200 and invalid_report["errors"][0]["code"] == "INVALID_ARCHIVE", "invalid ZIP error code")
status, data = req("GET", "/student/submissions/999999999")
check(status == 404, "unknown submission")
status, html = req("GET", f"/teacher/submissions/{submission_id}/view")
check(status == 200 and b"<!doctype html>" in html, "HTML report visualization")

# A more recent FAILED attempt must not replace the student's last OK attempt.
unique_student = "successful-" + uuid.uuid4().hex[:12]
ok_status, ok_attempt = upload(make_zip(), uuid.uuid4().hex, unique_student)
check(ok_status == 201 and ok_attempt["status"] == "OK", "successful attempt for summary")
bad_status, bad_attempt = upload(make_zip(readme=False), uuid.uuid4().hex, unique_student)
check(bad_status == 201 and bad_attempt["status"] == "FAILED", "later failed attempt for same student")
no_success_student = "failed-only-" + uuid.uuid4().hex[:12]
other_status, other_attempt = upload(make_zip(readme=False), uuid.uuid4().hex, no_success_student)
check(other_status == 201 and other_attempt["status"] == "FAILED", "student without successful attempts")
status, summary = req("GET", "/teacher/assignments/3/students/successful?page=1&pageSize=100")
check(status == 200, "successful students summary endpoint")
selected = {entry["studentId"]: entry for entry in summary["items"]}
check(selected[unique_student]["lastSuccessfulSubmission"]["id"] == ok_attempt["submissionId"],
      "summary selects most recent successful submission, not the most recent attempt")
check(no_success_student not in selected, "failed-only students excluded")
print("All smoke checks passed")
