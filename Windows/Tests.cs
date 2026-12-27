using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
        _ = LanFirewall.Check(executable);
    }

    public static async Task Run()
    {
        TestFirewallSetup();
        var root=Directory.CreateTempSubdirectory("RelayTest");
        var hub=new Hub(Path.Combine(root.FullName,"profile"),Path.Combine(root.FullName,"inbox"));
        using var receiver=new Receiver(hub,true,ex=>throw ex);
        using var client=new HttpClient(new HttpClientHandler {
            ServerCertificateCustomValidationCallback=(_,cert,_,_)=>cert!.Equals(hub.Certificate)
        }) {BaseAddress=new Uri("https://"+receiver.Endpoint), Timeout=TimeSpan.FromSeconds(10)};
        void Check(bool ok) { if(!ok) throw new Exception("Verification failed"); }
        async Task Pair(char ch)
        {
            var key=new string(ch,64);
            var ticket=JsonDocument.Parse(hub.Invite("127.0.0.1")).RootElement.GetProperty("ticket").GetString();
            client.DefaultRequestHeaders.Remove("X-Ticket");
            client.DefaultRequestHeaders.Remove("X-Key");
            client.DefaultRequestHeaders.Add("X-Ticket",ticket);
            client.DefaultRequestHeaders.Add("X-Key",key);
            (await client.PostAsync("/pair",null)).EnsureSuccessStatusCode();
            Check((await client.PostAsync("/pair",null)).StatusCode==HttpStatusCode.Unauthorized);
            client.DefaultRequestHeaders.Authorization=new("Bearer",key);
        }
        Check((await client.GetAsync("/queue")).StatusCode==HttpStatusCode.Unauthorized);
        await Pair('a');
        for(int i=0;i<2;i++)
        {
            var path="/upload/"+Guid.NewGuid();
            var url=path+"?size=6&name=test.txt&offset=";
            (await client.PutAsync(url+"0",new StringContent("abc"))).EnsureSuccessStatusCode();
            Check(await client.GetStringAsync(path)=="3");
            Check((await client.PutAsync(url+"0",new StringContent("abc"))).StatusCode==HttpStatusCode.Conflict);
            (await client.PutAsync(url+"3",new StringContent("def"))).EnsureSuccessStatusCode();
            Check(await client.GetStringAsync(path)=="done");
        }
        var file=Path.Combine(hub.Inbox,"test (2).txt");
        Check(File.ReadAllText(file)=="abcdef");
        var unrelated = Path.Combine(hub.Inbox, "unrelated-download.pdf");
        File.WriteAllText(unrelated, "other");
        Check(hub.ListReceived().Any(r => r.FullPath == file));
        Check(!hub.ListReceived().Any(r => r.FullPath == unrelated));
        File.Delete(unrelated);
        Check((await client.PutAsync("/upload/"+Guid.NewGuid()+"?size=1&offset=0&name=..%5Cx",new StringContent("x"))).StatusCode==HttpStatusCode.BadRequest);
        foreach(var folder in new[] { hub.Root, hub.Queue, root.FullName })
        {
            try { hub.Enqueue(folder); throw new Exception("App data archive was allowed"); }
            catch(InvalidOperationException) {}
        }
        Check(!Directory.EnumerateFiles(hub.Queue).Any());
        Check((await client.GetStringAsync("/health"))=="ok");
        var msgId = Guid.NewGuid();
        (await client.PutAsync($"/upload/{msgId}?size=12&name=Note.txt&offset=0&kind=text", new StringContent("hello online"))).EnsureSuccessStatusCode();
        Check(!File.Exists(Path.Combine(hub.Inbox, "Note.txt")));
        Check(hub.ListMessages().Any(m => m.Id == msgId && m.Text == "hello online"));
        var savedTxt = hub.SaveMessageAsText(msgId);
        Check(File.Exists(savedTxt) && File.ReadAllText(savedTxt) == "hello online");
        File.Delete(savedTxt);
        hub.DeleteMessage(msgId);
        Check(!hub.ListMessages().Any(m => m.Id == msgId));
        hub.Enqueue(file);
        Check(hub.Pending()==1);
        Check(hub.ListPending().Length==1);
        var item=(await client.GetFromJsonAsync<Item[]>("/queue"))!.Single();
        client.DefaultRequestHeaders.Range=new RangeHeaderValue(3,null);
        Check(await client.GetStringAsync("/queue/"+item.Id)=="def");
        client.DefaultRequestHeaders.Range=null;
        Check(hub.RemovePending(item.Id));
        Check(hub.Pending()==0);
        hub.Enqueue(file);
        hub.Enqueue(file);
        Check(hub.ClearPending()==2);
        Check(hub.Pending()==0);
        var altInbox=Path.Combine(root.FullName,"alt-inbox");
        hub.SetInbox(altInbox);
        Check(hub.Inbox==Path.GetFullPath(altInbox));
        hub.SetInbox(Path.Combine(root.FullName,"inbox"));
        hub.Enqueue(file);
        Check(hub.Pending()==1);
        hub.Forget();
        Check((await client.GetAsync("/queue")).StatusCode==HttpStatusCode.Unauthorized);
        await Pair('b');
        Check(hub.Pending()==0);
        Check(await client.GetStringAsync("/queue")=="[]");
        Check((await client.GetAsync("/queue/"+item.Id)).StatusCode==HttpStatusCode.NotFound);
        hub.Enqueue(hub.Inbox);
        var zip=(await client.GetFromJsonAsync<Item[]>("/queue"))!.Single();
        Check(zip.Name=="inbox.zip");
        using(var archive=new System.IO.Compression.ZipArchive(new MemoryStream(await client.GetByteArrayAsync("/queue/"+zip.Id)))) Check(archive.Entries.Count==2);
        (await client.DeleteAsync("/queue/"+zip.Id)).EnsureSuccessStatusCode();
        Check(await client.GetStringAsync("/queue")=="[]");
        receiver.Dispose();
        root.Delete(true);
    }
}

