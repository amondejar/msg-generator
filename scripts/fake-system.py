# A stand-in for a running Stratum system, for the smoke test of "stratum scenario run" (no Docker, no aspire run):
# each service answers on its Development port with its diagnostics (GET /_stratum/messaging, POST
# /_stratum/messaging/publish) and the publisher has a small API for its entity.
#
#   python3 fake-system.py --publish Orders:5123:orders.order-created:OrderCreated:/api/v1/orders \
#                          --listen Notifications:5124 [--listen Mailer:5125] [--dead-letter Notifications]
#
# POST <route> with a JSON object creates an item (400 when it's empty) and publishes the event, carrying the request's
# traceparent like the real outbox; GET <route>/<id> returns it. A listener says it processed each event 0.5 s after it
# was sent; one named in --dead-letter dead-letters the events whose payload has "boom" in it.
import argparse, datetime, json, re, threading, time, uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

parser = argparse.ArgumentParser()
parser.add_argument("--publish", required=True)
parser.add_argument("--listen", action="append", default=[])
parser.add_argument("--dead-letter", action="append", default=[])
args = parser.parse_args()
publisher, publisher_port, topic, event, route = args.publish.split(":")
listeners = {name: int(port) for name, port in (item.split(":") for item in args.listen)}
ports = {int(publisher_port): publisher, **{port: name for name, port in listeners.items()}}
lock = threading.Lock()
sent, items = [], {}

def iso(moment=None):
    return (moment or datetime.datetime.now(datetime.timezone.utc)).isoformat().replace("+00:00", "Z")

def trace_of(headers):
    match = re.match(r"^00-([0-9a-f]{32})-", headers.get("traceparent") or "")
    return match.group(1) if match else None

def publish(payload, trace):
    message = str(uuid.uuid4())
    payload = dict(payload, eventId=message, occurredAt=iso())
    with lock:
        sent.append({"messageId": message, "topic": topic, "type": event, "occurredAt": iso(), "sentAt": iso(), "status": "sent",
                     "attempts": 0, "nextAttemptAt": None, "lastError": None, "correlationId": trace, "traceId": trace,
                     "payload": json.dumps(payload), "at": time.time()})
    return message

class Handler(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def service(self):
        return ports[self.server.server_address[1]]

    def reply(self, code, body):
        data = json.dumps(body).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def body(self):
        length = int(self.headers.get("Content-Length") or 0)
        return json.loads(self.rfile.read(length)) if length else None

    def do_GET(self):
        name = self.service()
        if self.path.startswith("/_stratum/messaging"):
            with lock:
                rows = list(sent)
            snapshot = {"service": name, "broker": "kafka", "generatedAt": iso(), "handles": [], "sent": [], "received": [], "problems": []}
            if name == publisher:
                snapshot["sent"] = [{k: v for k, v in r.items() if k != "at"} for r in rows]
            else:
                snapshot["handles"] = [{"topic": topic, "consumer": f"{event}Handler", "event": event}]
                for r in rows:
                    if time.time() - r["at"] < 0.5:
                        continue
                    boom = name in args.dead_letter and "boom" in r["payload"]
                    snapshot["received"].append({
                        "messageId": r["messageId"], "consumer": f"{name}.{event}Handler", "topic": topic, "source": publisher.lower(),
                        "correlationId": r["correlationId"], "traceId": r["traceId"], "receivedAt": r["sentAt"], "updatedAt": r["sentAt"],
                        "status": "deadLettered" if boom else "processed", "attempts": 3 if boom else 1, "durationMs": 7,
                        "lastError": "System.InvalidOperationException: boom" if boom else None})
            return self.reply(200, snapshot)
        match = re.match(rf"^{re.escape(route)}/([0-9a-f-]+)$", self.path)
        if name == publisher and match:
            item = items.get(match.group(1))
            return self.reply(200, item) if item else self.reply(404, {"title": "Not Found", "status": 404})
        self.reply(404, {"title": "Not Found", "status": 404})

    def do_POST(self):
        name, body = self.service(), self.body() or {}
        if self.path == "/_stratum/messaging/publish":
            if name != publisher or body.get("topic") != topic:
                return self.reply(422, {"ok": False, "message": f"{name} has no integration event with the topic '{body.get('topic')}'."})
            message = publish(body.get("payload") or {}, trace_of(self.headers))
            return self.reply(200, {"ok": True, "message": f"{event} {message} is in the outbox", "messageId": message})
        if name == publisher and self.path == route:
            if not body:
                return self.reply(400, {"title": "One or more validation errors occurred.", "status": 400, "errors": {"Number": ["Number is required."]}})
            item = dict(body, id=str(uuid.uuid4()))
            items[item["id"]] = item
            publish({"id": item["id"], **body}, trace_of(self.headers))
            return self.reply(201, item)
        self.reply(404, {"title": "Not Found", "status": 404})

for port in ports:
    threading.Thread(target=ThreadingHTTPServer(("127.0.0.1", port), Handler).serve_forever, daemon=True).start()
print("ready", flush=True)
while True:
    time.sleep(3600)
