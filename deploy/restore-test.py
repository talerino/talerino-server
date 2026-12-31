"""What two people and an administrator do in a real installation, for restore.test.sh. Made-up data, only Python's own library.
  restore-test.py fill    <state.json> <link of Ana> <link of Bor>    makes accounts, payments, documents and the rest over the API
  restore-test.py admin   <command that runs create-admin>            answers its questions, with ADMIN_PASSWORD
  restore-test.py compare <state.json>                                signs in as they do and compares everything; then goes on working"""
import base64, hashlib, hmac, http.cookiejar, json, os, re, ssl, struct, subprocess, sys, time, urllib.error, urllib.parse, urllib.request
from datetime import date, timedelta

SITE, CONSOLE = os.environ.get("SITE", "https://localhost"), os.environ.get("CONSOLE", "http://localhost:8081")
PASSWORD = "green-Kettle-41-window"
PDF = b"%PDF-1.7\nThe lease of a made-up flat\n%%EOF"
BIG = b"%PDF-1.7\n" + hashlib.shake_256(b"made up").digest(3_000_000) + b"\n%%EOF"  # more than one sealed part
PHOTO = base64.b64decode("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==")
# Everything these give must be the same afterwards, for each of the two.
SEEN = ["me", "accounts", "entries/recent", "categories", "payees", "products", "stock", "projects", "documents", "communities", "planned", "shopping-lists", "locations", "events", "networth", "preferences", "receipts/scans", "sources"]


def stop(why):
    sys.exit(f"FAILED: {why}")


class Cookies(http.cookiejar.DefaultCookiePolicy):
    def return_ok_secure(self, cookie, request):
        return True  # as browsers do it for http://localhost


class Browser:
    def __init__(self):
        no_check = ssl.create_default_context()
        no_check.check_hostname, no_check.verify_mode = False, ssl.CERT_NONE  # localhost has Caddy's own certificate
        self.open = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar(Cookies())), urllib.request.HTTPSHandler(context=no_check)).open

    def raw(self, method, address, body=None, headers=None):
        request = urllib.request.Request(address if "://" in address else SITE + address, body, {"X-Ctrack-Csrf": "1", **(headers or {})}, method=method)
        try:
            with self.open(request, timeout=60) as answer:
                return answer.status, answer.read(), answer.geturl()
        except urllib.error.HTTPError as e:
            return e.code, e.read(), address

    def json(self, method, address, body=None):
        status, text, _ = self.raw(method, address, None if body is None else json.dumps(body).encode(), {"Content-Type": "application/json"})
        if status >= 300:
            stop(f"{method} {address}: {status} {text[:300]!r}")
        return json.loads(text) if text else None

    def get(self, address):
        return self.json("GET", address)

    def post(self, address, body):
        return self.json("POST", address, body)

    def upload(self, name, content, address="/api/documents"):
        status, text, _ = self.raw("POST", address, content, {"X-File-Name": urllib.parse.quote(name), "Content-Type": "application/octet-stream"})
        if status != 201:
            stop(f"Storing {name}: {status} {text[:300]!r}")
        return json.loads(text)


def code(secret, step):
    digest = hmac.new(base64.b32decode(secret + "=" * (-len(secret) % 8)), struct.pack(">Q", step), hashlib.sha1).digest()
    at = digest[-1] & 15
    return f"{(struct.unpack('>I', digest[at:at + 4])[0] & 0x7fffffff) % 1_000_000:06}"


def ready():
    """Passwords are offered a moment after the first invitation, or after a start."""
    for _ in range(60):
        status, text, _ = Browser().raw("GET", "/auth/methods")
        if status == 200 and json.loads(text)["password"]:
            return
        time.sleep(1)
    stop("Signing in with a password is not offered")


def fill(state, *links):
    ready()
    today, people = date.today(), []
    for link, name in zip(links, ("Ana", "Bor")):
        b = Browser()
        made = b.post("/auth/local/link/accept", {"token": link.split("#")[1], "name": f"{name} Marked", "password": PASSWORD})
        people.append((b, made["codes"]))
    (ana, _), (bor, codes) = people
    secret = ana.post("/api/sign-in/factor", {})["secret"]
    step = int(time.time()) // 30
    ana.post("/api/sign-in/factor/confirm", {"code": code(secret, step)})

    home = ana.post("/api/communities", {"name": "Home"})["id"]
    bor.post("/api/community-links/join", {"token": ana.post(f"/api/communities/{home}/links", {"role": "member"})["token"]})
    own = ana.post("/api/accounts", {"name": "Marked everyday", "currency": "EUR", "type": "checking", "openingMinor": 100_000})["id"]
    savings = ana.post("/api/accounts", {"name": "Savings", "currency": "EUR", "type": "savings"})["id"]
    dollars = bor.post("/api/accounts", {"name": "Dollars", "currency": "USD", "type": "checking"})["id"]
    shared = ana.post("/api/accounts", {"name": "Household", "currency": "EUR", "type": "checking", "communityId": home, "communityRole": "contributor"})["id"]
    category = ana.post("/api/categories", {"name": "Home and garden", "kind": "expense"})["id"]
    for day in range(40):
        on = f"{today - timedelta(day)}"
        ana.post("/api/entries", {"accountId": own, "kind": "expense", "occurredOn": on, "amountMinor": 1_000 + day, "payee": f"Shop č{day % 7}", "note": "Marked note ž", "categoryId": category, "tags": ["trip"]})
        ana.post("/api/entries", {"accountId": shared, "kind": "expense", "occurredOn": on, "amountMinor": 500 + day, "payee": "Market"})
        bor.post("/api/entries", {"accountId": dollars, "kind": "income", "occurredOn": on, "amountMinor": 700 + day})
    entry = ana.post("/api/entries", {"accountId": own, "toAccountId": savings, "kind": "transfer", "occurredOn": f"{today}", "amountMinor": 25_000})["id"]

    ana.post("/api/projects", {"name": "Kitchen", "currency": "EUR", "budgetMinor": 500_000, "communityId": home})
    ana.post("/api/planned", {"name": "Rent", "nextDue": f"{today + timedelta(5)}", "expectedMinor": 60_000, "intervalUnit": "month", "intervalCount": 1, "accountId": own})
    ana.post("/api/events", {"title": "Dentist", "startsOn": f"{today + timedelta(9)}", "startsAt": "10:30", "place": "Main street", "expectedMinor": 4_000, "currency": "EUR"})
    product = ana.post("/api/products", {"name": "Milk", "unit": "l", "isFood": True, "communityId": home})["id"]
    ana.post("/api/stock", {"productId": product, "qty": 3, "purchasedOn": f"{today}"})

    lease = ana.upload("lease č.pdf", PDF)
    ana.upload("lease č.pdf", PDF + b"2", f"/api/documents/{lease['id']}/versions")
    ana.post(f"/api/documents/{lease['id']}/links", {"kind": "account", "recordId": own})
    ana.upload("plan.pdf", BIG, f"/api/documents?community={home}")
    bor.upload("own.pdf", PDF + b"3")
    edge = "restoretest"
    photo = f'--{edge}\r\nContent-Disposition: form-data; name="file"; filename="a.png"\r\nContent-Type: image/png\r\n\r\n'.encode() + PHOTO + f"\r\n--{edge}--\r\n".encode()
    status, text, _ = ana.raw("POST", "/api/receipts/scans", photo, {"Content-Type": f"multipart/form-data; boundary={edge}"})
    if status != 202:
        stop(f"The photo: {status} {text[:200]!r}")
    # The worker looks at the photo by itself, and here there is no reader for it. Waited for, or it would be the difference afterwards.
    for _ in range(int(os.environ.get("WORKER_WAIT", "60"))):
        if ana.get(f"/api/receipts/scans/{json.loads(text)['id']}")["status"] != "pending":
            break
        time.sleep(1)
    else:
        stop("The worker did not look at the photo")
    ana.get("/api/notifications")  # the server's own key pair for notifications
    json.dump({"secret": secret, "step": step, "codes": codes, "own": own, "entry": entry, "photo": json.loads(text)["id"], "ana": look(ana), "bor": look(bor)}, open(state, "w"))
    print("Filled: 2 people, 4 accounts, 121 entries, 4 stored files, a photo, a project, a planned payment, an event, stock")


def look(b):
    """All a person sees, and what is in each document they can open."""
    seen = {what: b.get(f"/api/{what}") for what in SEEN}
    files = {}
    for d in seen["documents"]:
        for v in b.get(f"/api/documents/{d['id']}")["versions"]:
            status, content, _ = b.raw("GET", f"/api/document-versions/{v['id']}/file")
            if status != 200:
                stop(f"A document cannot be opened: {status} {content[:200]!r}")
            files[v["id"]] = hashlib.sha256(content).hexdigest()
    seen["files"] = files
    return seen


def compare(state):
    was = json.load(open(state))
    ready()
    ana, bor = Browser(), Browser()
    if ana.raw("GET", "/api/me")[0] != 401:
        stop("Open to somebody who has not signed in")
    if ana.raw("POST", "/auth/local/sign-in", json.dumps({"email": "ana@example.com", "password": "not-hers-at-all"}).encode(), {"Content-Type": "application/json"})[0] < 400:
        stop("A wrong password was accepted")
    if ana.post("/auth/local/sign-in", {"email": "ana@example.com", "password": PASSWORD})["next"] != "code":
        stop("The second factor is not asked for")
    while (step := int(time.time()) // 30) <= was["step"]:
        time.sleep(1)  # each code counts once, also over a restore
    ana.post("/auth/local/code", {"code": code(was["secret"], step)})
    bor.post("/auth/local/sign-in", {"email": "bor@example.com", "password": PASSWORD})
    for name, b in (("ana", ana), ("bor", bor)):
        now = look(b)
        for what, before in was[name].items():
            if now[what] != before:
                stop(f"{name} sees something else under {what}:\n  before {json.dumps(before)[:600]}\n  now    {json.dumps(now[what])[:600]}")
    if ana.raw("GET", f"/api/receipts/scans/{was['photo']}/image")[1] != PHOTO:
        stop("The photo of the receipt is another one")
    # Still nobody else's.
    text = json.dumps(look(bor))
    if "Marked everyday" in text or "Marked note" in text or was["own"] in text:
        stop("Bor sees what is only Ana's")
    if bor.raw("GET", f"/api/receipts/scans/{was['photo']}/image")[0] != 404:
        stop("Bor can open Ana's photo")
    # And it goes on: writing, storing, a recovery code, notifications.
    balance = lambda: next(a["balanceMinor"] for a in ana.get("/api/accounts") if a["id"] == was["own"])
    before = balance()
    ana.post("/api/entries", {"accountId": was["own"], "kind": "expense", "occurredOn": f"{date.today()}", "amountMinor": 1_234})
    if balance() != before - 1_234:
        stop("A new entry does not count")
    new = ana.upload("after.pdf", PDF + b"after")
    if ana.raw("GET", f"/api/document-versions/{new['versionId']}/file")[1] != PDF + b"after":
        stop("A new document cannot be opened")
    ana.get("/api/notifications")
    Browser().post("/auth/local/recover", {"email": "bor@example.com", "code": was["codes"][0], "password": PASSWORD + "2"})
    Browser().post("/auth/local/sign-in", {"email": "bor@example.com", "password": PASSWORD + "2"})
    console(os.environ["ADMIN_PASSWORD"])
    print("The same for both, down to every file; and it goes on working")


def admin(*command):
    run = subprocess.Popen(command, stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True, bufsize=1)
    run.stdin.write(os.environ["ADMIN_PASSWORD"] + "\n")
    run.stdin.flush()
    secret = next((line.split()[1] for line in run.stdout if line.strip().startswith("secret:")), None) or stop("No secret for the administrator")
    print(code(secret, int(time.time()) // 30), file=run.stdin, flush=True)
    run.stdin.close(), run.stdout.read()
    if run.wait() != 0:
        stop("The administrator was not created")


def console(password):
    b = Browser()
    token = re.search(rb'name="__RequestVerificationToken"[^>]*value="([^"]+)"', b.raw("GET", f"{CONSOLE}/Login")[1])
    if not token:
        stop("The console shows no sign-in page")
    form = urllib.parse.urlencode({"UserName": "keeper", "Password": password, "__RequestVerificationToken": token[1].decode()}).encode()
    if "LoginWith2fa" not in b.raw("POST", f"{CONSOLE}/Login", form)[2]:
        stop("The console's administrator cannot sign in")


if __name__ == "__main__":
    {"fill": fill, "admin": admin, "compare": compare}[sys.argv[1]](*sys.argv[2:])
