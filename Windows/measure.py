"""Run after a Release build. The receiver uses a disposable profile and loopback only."""
import hashlib, http.client, json, os, secrets, ssl, subprocess, tempfile, time, uuid
from pathlib import Path

exe = Path(__file__).resolve().parent / "bin/Release/net8.0-windows/Relay.exe"
for mode in ["--measure-idle","--measure-transfer"]:
    proc = subprocess.Popen([str(exe), mode], creationflags=subprocess.CREATE_NO_WINDOW)
    result = Path(tempfile.gettempdir()) / f"Relay-{proc.pid}.txt"
    if mode == "--measure-transfer":
        config = result.with_suffix(".json")
        for _ in range(200):
            if config.exists(): break
            time.sleep(.05)
        settings = json.loads(config.read_text())
        invite = settings["invite"]
        # The test server is self-signed. Pin its exact certificate before sending secrets.
        conn = http.client.HTTPSConnection("127.0.0.1", settings["port"], timeout=10, context=ssl._create_unverified_context())
        conn.connect()
        assert hashlib.sha256(conn.sock.getpeercert(binary_form=True)).hexdigest().upper() == invite["pin"]
        key = secrets.token_hex(32)
        conn.request("POST","/pair",b"",{"X-Key":key,"X-Ticket":invite["ticket"]})
        resp = conn.getresponse()
        assert resp.status == 200
        resp.read()
        path = "/upload/"+str(uuid.uuid4())
        block = os.urandom(4*1024*1024)
        digest = hashlib.sha256(b"test.bin\0")
        for _ in range(8):
            digest.update(block)
        for index in range(8):
            conn.request("PUT",f"{path}?name=test.bin&size={8*len(block)}&offset={index*len(block)}&digest={digest.hexdigest()}",block,
                         {"Authorization":"Bearer "+key})
            resp = conn.getresponse()
            assert resp.status == 200
            resp.read()
        conn.close()
        assert Path(settings["inbox"],"test.bin").read_bytes() == block*8
        print("Verified 32 MiB received",flush=True)
        config.unlink()
    assert proc.wait(timeout=32)==0
    print(mode,result.read_text(),flush=True)
    result.unlink()
