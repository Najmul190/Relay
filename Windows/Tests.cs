using System.Text.Json;
using System.Net;
using System.Net.Http.Headers;

static class Tests
{
    public static async Task Run()
    {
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
        Check((await client.PutAsync("/upload/"+Guid.NewGuid()+"?size=1&offset=0&name=..%5Cx",new StringContent("x"))).StatusCode==HttpStatusCode.BadRequest);
        foreach(var folder in new[] { hub.Root, hub.Queue, root.FullName })
        {
            try { hub.Enqueue(folder); throw new Exception("App data archive was allowed"); }
            catch(InvalidOperationException) {}
        }
        Check(!Directory.EnumerateFiles(hub.Queue).Any());
        hub.Enqueue(file);
        Check(hub.Pending()==1);
        var item=(await client.GetFromJsonAsync<Item[]>("/queue"))!.Single();
        client.DefaultRequestHeaders.Range=new RangeHeaderValue(3,null);
        Check(await client.GetStringAsync("/queue/"+item.Id)=="def");
        client.DefaultRequestHeaders.Range=null;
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
        hub.Enqueue(file);
        var cancelled=hub.PendingItems().Single();
        hub.CancelDelivery(cancelled.Id);
        hub.CancelDelivery(cancelled.Id);
        Check(hub.PendingItems().Length==0 && File.Exists(file));
        Check((await client.GetAsync("/queue/"+cancelled.Id)).StatusCode==HttpStatusCode.NotFound);
        receiver.Dispose();
        root.Delete(true);
    }
}

