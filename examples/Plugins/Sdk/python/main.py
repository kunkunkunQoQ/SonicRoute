from sonicroute import run


def receive(frame, send):
    if frame["type"] == "action":
        send({"type": "result", "id": frame["id"], "ok": True, "text": "python"})


run(["ping"], receive)
