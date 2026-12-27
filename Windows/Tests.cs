using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

static class Tests
{
    static void TestFirewallSetup()
    {
        var executable = Path.Combine(Path.GetTempPath(), "Relay Firewall Test", "Relay.exe");
        var command = LanFirewall.CreateAllowCommand(executable);
        string[] expected =
        [
            "advfirewall", "firewall", "add", "rule", "name=Relay (Private local network)",
            "dir=in", "action=allow", $"program={executable}", "profile=private",
            "protocol=TCP", "localport=48731", "remoteip=LocalSubnet", "edge=no", "enable=yes"
        ];
        if (!command.UseShellExecute || command.Verb != "runas" ||
            !command.ArgumentList.SequenceEqual(expected))
            throw new InvalidOperationException("Relay must request approval for a firewall rule scoped to its executable and the private LAN.");
        if (LanFirewall.AllowsLocalSubnet("192.168.50.6") || !LanFirewall.AllowsLocalSubnet("LocalSubnet") ||
            !LanFirewall.AllowsLocalSubnet("192.168.50.6, localsubnet"))
            throw new InvalidOperationException("A rule for one address must not be reported as local subnet access.");
        // Must gracefully return Access.Unknown instead of throwing in restricted/sandboxed environments.
        _ = LanFirewall.Check(executable);
    }

    static void TestFilenameAndUrlHelpers()
    {
        void Check(bool ok, string msg) { if (!ok) throw new Exception("Verification failed: " + msg); }
        Check(RelayHelpers.IsValidFileName("report-2026.pdf"), "valid filename");
        Check(!RelayHelpers.IsValidFileName("CON.txt"), "reserved DOS name");
        Check(!RelayHelpers.IsValidFileName("invoice\u202Egpj.exe"), "BiDi override char");
        Check(!RelayHelpers.IsValidFileName("bad\0name.txt"), "control char");
        Check(!RelayHelpers.IsValidFileName("trailing."), "trailing dot");
        Check(RelayHelpers.IsExecutableExtension("tool.exe"), "exe detection");
        Check(RelayHelpers.IsExecutableExtension("script.ps1"), "ps1 detection");
        Check(!RelayHelpers.IsExecutableExtension("photo.jpg"), "non-exe detection");
        Check(RelayHelpers.ExtractSingleHttpUrl("https://example.com/path") == "https://example.com/path", "valid https url");
        Check(RelayHelpers.ExtractSingleHttpUrl("javascript:alert(1)") == null, "reject javascript url");
        Check(RelayHelpers.ExtractSingleHttpUrl("hello world") == null, "reject non-url");
        Check(GlobalHotkeyManager.Format(GlobalHotkeyManager.DefaultModifiers, GlobalHotkeyManager.DefaultVirtualKey) == "Win + Shift + O", "default hotkey format");
        Check(GlobalHotkeyManager.Format(GlobalHotkeyManager.ModControl | GlobalHotkeyManager.ModAlt, 0x52) == "Ctrl + Alt + R", "custom hotkey format");
    }

    public static async Task Run()
    {
        TestFirewallSetup();
        TestFilenameAndUrlHelpers();

        var root = Directory.CreateTempSubdirectory("RelayTest");
        var profileDir = Path.Combine(root.FullName, "profile");
        var inboxDir = Path.Combine(root.FullName, "inbox");
        var hub = new Hub(profileDir, inboxDir);
        using var receiver = new Receiver(hub, true, ex => throw ex);
        using var client = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert!.Equals(hub.Certificate)
        }) { BaseAddress = new Uri("https://" + receiver.Endpoint), Timeout = TimeSpan.FromSeconds(10) };

        void Check(bool ok, string detail = "") { if (!ok) throw new Exception("Verification failed" + (detail.Length > 0 ? ": " + detail : "")); }

        async Task<string> Pair(char ch, string deviceName = "Test iPhone")
        {
            var key = new string(ch, 64);
            var ticket = JsonDocument.Parse(hub.Invite("127.0.0.1")).RootElement.GetProperty("ticket").GetString();
            using var req = new HttpRequestMessage(HttpMethod.Post, "/pair");
            req.Headers.Add("X-Ticket", ticket);
            req.Headers.Add("X-Key", key);
            req.Headers.Add("X-Device-Name", deviceName);
            (await client.SendAsync(req)).EnsureSuccessStatusCode();

            // Reusing the same one-time ticket must fail.
            using var replay = new HttpRequestMessage(HttpMethod.Post, "/pair");
            replay.Headers.Add("X-Ticket", ticket);
            replay.Headers.Add("X-Key", key);
            Check((await client.SendAsync(replay)).StatusCode == HttpStatusCode.Unauthorized, "ticket replay rejected");
            return key;
        }

        // Unauthenticated queue fails.
        Check((await client.GetAsync("/queue")).StatusCode == HttpStatusCode.Unauthorized, "unauth queue");

        // Pairing rate/ticket lockout after bad attempts.
        var badTicket = JsonDocument.Parse(hub.Invite("127.0.0.1")).RootElement.GetProperty("ticket").GetString();
        for (int i = 0; i < 5; i++)
        {
            using var bad = new HttpRequestMessage(HttpMethod.Post, "/pair");
            bad.Headers.Add("X-Ticket", "wrong-" + i);
            bad.Headers.Add("X-Key", new string('z', 64));
            Check((await client.SendAsync(bad)).StatusCode == HttpStatusCode.Unauthorized, "bad ticket");
        }
        // Ticket should now be invalidated after 5 consecutive failures.
        using (var nowInvalid = new HttpRequestMessage(HttpMethod.Post, "/pair"))
        {
            nowInvalid.Headers.Add("X-Ticket", badTicket);
            nowInvalid.Headers.Add("X-Key", new string('a', 64));
            Check((await client.SendAsync(nowInvalid)).StatusCode == HttpStatusCode.Unauthorized, "ticket locked out");
        }

        // Pair device A.
        var keyA = await Pair('a', "Primary iPhone");
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", keyA);
        Check(hub.ListDevices().Length == 1 && hub.ListDevices()[0].Name == "Primary iPhone", "device A paired");

        // Verify DPAPI identity file was written and reloads with matching thumbprint.
        var dpapiFile = Path.Combine(profileDir, "identity.pfx.dpapi");
        Check(File.Exists(dpapiFile), "DPAPI identity stored");
        var reloadHub = new Hub(profileDir, inboxDir);
        Check(reloadHub.Certificate.Thumbprint == hub.Certificate.Thumbprint, "DPAPI identity reloads cleanly");

        // Chunked upload with SHA-256 verification and metadata consistency enforcement.
        var expectedSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("abcdef")));
        for (int i = 0; i < 2; i++)
        {
            var path = "/upload/" + Guid.NewGuid();
            var url = path + "?size=6&name=test.txt&offset=";
            (await client.PutAsync(url + "0", new StringContent("abc"))).EnsureSuccessStatusCode();
            Check(await client.GetStringAsync(path) == "3", "resume offset 3");
            Check((await client.PutAsync(url + "0", new StringContent("abc"))).StatusCode == HttpStatusCode.Conflict, "duplicate offset conflict");
            // Metadata mismatch on subsequent chunk must be rejected.
            Check((await client.PutAsync(path + "?size=6&name=evil.exe&offset=3", new StringContent("def"))).StatusCode == HttpStatusCode.Conflict, "metadata mismatch rejected");
            using var finalReq = new HttpRequestMessage(HttpMethod.Put, url + "3") { Content = new StringContent("def") };
            finalReq.Headers.Add("X-SHA256", expectedSha);
            (await client.SendAsync(finalReq)).EnsureSuccessStatusCode();
            Check(await client.GetStringAsync(path) == "done", "upload done");
        }

        // Corrupted checksum must return 422 and clean up partial.
        var badShaId = Guid.NewGuid();
        using (var badShaReq = new HttpRequestMessage(HttpMethod.Put, $"/upload/{badShaId}?size=3&name=bad.txt&offset=0") { Content = new StringContent("xyz") })
        {
            badShaReq.Headers.Add("X-SHA256", new string('0', 64));
            Check((await client.SendAsync(badShaReq)).StatusCode == HttpStatusCode.UnprocessableEntity, "checksum mismatch returns 422");
            Check(!File.Exists(Path.Combine(hub.Inbox, "bad.txt")), "bad checksum file not saved");
        }

        var file = Path.Combine(hub.Inbox, "test (2).txt");
        Check(File.ReadAllText(file) == "abcdef", "duplicate filename suffix");
        var unrelated = Path.Combine(hub.Inbox, "unrelated-download.pdf");
        File.WriteAllText(unrelated, "other");
        Check(hub.ListReceived().Any(r => r.FullPath == file), "tracked received file");
        Check(!hub.ListReceived().Any(r => r.FullPath == unrelated), "unrelated file excluded");
        File.Delete(unrelated);

        // Path traversal & BiDi filenames rejected.
        Check((await client.PutAsync("/upload/" + Guid.NewGuid() + "?size=1&offset=0&name=..%5Cx", new StringContent("x"))).StatusCode == HttpStatusCode.BadRequest, "path traversal rejected");
        Check((await client.PutAsync("/upload/" + Guid.NewGuid() + "?size=1&offset=0&name=" + Uri.EscapeDataString("a\u202Eb.txt"), new StringContent("x"))).StatusCode == HttpStatusCode.BadRequest, "BiDi filename rejected");

        // Private app data folders cannot be enqueued.
        foreach (var folder in new[] { hub.Root, hub.Queue, root.FullName })
        {
            try { hub.Enqueue(folder); throw new Exception("App data archive was allowed"); }
            catch (InvalidOperationException) { }
        }
        Check(!Directory.EnumerateFiles(hub.Queue).Any(), "queue empty after blocked enqueues");
        Check(await client.GetStringAsync("/health") == "ok", "health ok");

        // Inline message flow.
        var msgId = Guid.NewGuid();
        (await client.PutAsync($"/upload/{msgId}?size=12&name=Note.txt&offset=0&kind=text", new StringContent("hello online"))).EnsureSuccessStatusCode();
        Check(!File.Exists(Path.Combine(hub.Inbox, "Note.txt")), "inline message not written as file");
        Check(hub.ListMessages().Any(m => m.Id == msgId && m.Text == "hello online" && m.FromDevice == "Primary iPhone"), "message recorded with device name");
        var savedTxt = hub.SaveMessageAsText(msgId);
        Check(File.Exists(savedTxt) && File.ReadAllText(savedTxt) == "hello online", "message saved as txt");
        File.Delete(savedTxt);
        hub.DeleteMessage(msgId);
        Check(!hub.ListMessages().Any(m => m.Id == msgId), "message deleted");

        // Multi-device pairing & per-device queues + SHA-256 on queued items.
        var keyB = await Pair('b', "Work iPad");
        Check(hub.ListDevices().Length == 2, "two devices paired");
        var devA = hub.ListDevices().First(d => d.Name == "Primary iPhone");
        var devB = hub.ListDevices().First(d => d.Name == "Work iPad");

        hub.Enqueue(file, "file", devA.Id);
        Check(hub.Pending(devA.Id) == 1 && hub.Pending(devB.Id) == 0, "targeted queue for device A only");

        var item = (await client.GetFromJsonAsync<Item[]>("/queue"))!.Single();
        Check(item.Sha256 == expectedSha, "queued item includes SHA-256");

        // Range download check.
        client.DefaultRequestHeaders.Range = new RangeHeaderValue(3, null);
        Check(await client.GetStringAsync("/queue/" + item.Id) == "def", "range download");
        client.DefaultRequestHeaders.Range = null;

        // SSE /events delivers queue event when a file is enqueued.
        using (var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            using var sseReq = new HttpRequestMessage(HttpMethod.Get, "/events");
            using var sseResp = await client.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
            sseResp.EnsureSuccessStatusCode();
            await using var stream = await sseResp.Content.ReadAsStreamAsync(sseCts.Token);
            using var reader = new StreamReader(stream);
            var firstLine = await reader.ReadLineAsync(sseCts.Token);
            Check(firstLine == ": connected", "SSE connected banner");
            hub.Enqueue(file, "file", devA.Id);
            bool gotEvent = false;
            while (!sseCts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(sseCts.Token);
                if (line == "event: queue") { gotEvent = true; break; }
            }
            Check(gotEvent, "SSE received queue notification");
        }

        // Revoking device A cleans up its queued items and leaves device B intact.
        Check(hub.ForgetDevice(devA.Id), "forgot device A");
        Check((await client.GetAsync("/queue")).StatusCode == HttpStatusCode.Unauthorized, "device A revoked");
        Check(hub.Pending(devA.Id) == 0 && hub.ListDevices().Length == 1, "device A artifacts cleaned");

        // Switch client to device B.
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", keyB);
        Check(await client.GetStringAsync("/queue") == "[]", "device B queue empty");
        Check((await client.GetAsync("/queue/" + item.Id)).StatusCode == HttpStatusCode.NotFound, "device B cannot read device A item");

        // Folder ZIP enqueue & delete.
        hub.Enqueue(hub.Inbox);
        var zip = (await client.GetFromJsonAsync<Item[]>("/queue"))!.Single();
        Check(zip.Name == "inbox.zip" && !string.IsNullOrEmpty(zip.Sha256), "folder zip queued with sha256");
        using (var archive = new System.IO.Compression.ZipArchive(new MemoryStream(await client.GetByteArrayAsync("/queue/" + zip.Id))))
            Check(archive.Entries.Count == 2, "zip contains 2 files");
        (await client.DeleteAsync("/queue/" + zip.Id)).EnsureSuccessStatusCode();
        Check(await client.GetStringAsync("/queue") == "[]", "queue cleared after delete");

        // Forget all cleans up cleanly.
        hub.Enqueue(file);
        hub.Forget();
        Check(!hub.Paired && !Directory.EnumerateFiles(hub.Queue).Any(), "forget all deletes orphaned queue files");

        await receiver.DisposeAsync();
        root.Delete(true);
    }
}
