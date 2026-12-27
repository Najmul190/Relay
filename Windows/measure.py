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
        chunks = 8
        size = chunks * len(block)
        digest = hashlib.sha256(b"test.bin\0")
        for _ in range(chunks):
            digest.update(block)
        started = time.perf_counter()
        for index in range(chunks):
            conn.request("PUT",f"{path}?name=test.bin&size={size}&offset={index*len(block)}&digest={digest.hexdigest()}",block,
                         {"Authorization":"Bearer "+key})
            resp = conn.getresponse()
            assert resp.status == 200
            resp.read()
        elapsed = time.perf_counter() - started
        conn.close()
        with Path(settings["inbox"], "test.bin").open("rb") as received:
            for _ in range(chunks):
                assert received.read(len(block)) == block
            assert not received.read(1)
        print(f"Verified {size // 1048576} MiB received in {elapsed:.3f}s ({size / 1048576 / elapsed:.1f} MiB/s over loopback)", flush=True)
        config.unlink()
    assert proc.wait(timeout=32)==0
    sample = result.read_text()
    if mode == "--measure-transfer":
        assert sample.endswith(f" private across {chunks} chunks"), "Missing per-chunk memory samples"
    print(mode, sample, flush=True)
    result.unlink()
