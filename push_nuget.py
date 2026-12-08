import os
import sys
import uuid
import urllib.request
import urllib.error

sys.stdout.reconfigure(encoding="utf-8")

API_KEY = os.environ.get("NUGET_API_KEY", "")
ENDPOINT = "https://www.nuget.org/api/v2/package"
DIRECTORY = r"C:\Users\29361\Tianxi\VisionFlow\artifacts\nuget"

if not API_KEY:
    print("缺少 NUGET_API_KEY")
    sys.exit(1)

targets = sys.argv[1:]
if not targets:
    targets = sorted(f for f in os.listdir(DIRECTORY) if f.endswith(".nupkg"))

failed = 0
for name in targets:
    path = os.path.join(DIRECTORY, name)
    if not os.path.exists(path):
        print("missing", path)
        failed += 1
        continue

    boundary = "----VisionFlow" + uuid.uuid4().hex
    with open(path, "rb") as handle:
        payload = handle.read()

    head = (
        f"--{boundary}\r\n"
        f'Content-Disposition: form-data; name="package"; filename="{name}"\r\n'
        "Content-Type: application/octet-stream\r\n\r\n"
    ).encode("ascii")
    tail = f"\r\n--{boundary}--\r\n".encode("ascii")

    request = urllib.request.Request(ENDPOINT, data=head + payload + tail, method="PUT")
    request.add_header("X-NuGet-ApiKey", API_KEY)
    request.add_header("Content-Type", f"multipart/form-data; boundary={boundary}")
    request.add_header("User-Agent", "NuGet Command Line/6.11.1 (VisionFlow)")
    request.add_header("X-NuGet-Client-Version", "6.11.1")

    try:
        with urllib.request.urlopen(request, timeout=600) as response:
            print(f"OK {name} -> {response.status} {response.reason}")
    except urllib.error.HTTPError as error:
        body = error.read()[:400].decode("utf-8", "ignore")
        print(f"FAIL {name} -> {error.code} {error.reason} {body}")
        if error.code in (409,):
            print("  （该版本已存在，视为已完成）")
        else:
            failed += 1
    except Exception as error:
        print(f"FAIL {name} -> {type(error).__name__} {error}")
        failed += 1

print("failed", failed)
sys.exit(0 if failed == 0 else 1)