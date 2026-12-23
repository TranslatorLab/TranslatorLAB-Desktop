using TranslatorLab.App;
using System.Reflection;
using System.Security.Cryptography;
var version=args[2];
var root=Path.GetFullPath(args[0]);
var feed=UpdateClient.ParseFeed(File.ReadAllText(Path.Combine(root,"update-url.txt")));
if(args.Length>4 && args[4].Length>0)
{
    Console.WriteLine("Explicit feed migration test; old-client redirect discovery is not covered.");
    feed=UpdateClient.ParseFeed(args[4]);
}
var client=new UpdateClient(root,version,feed);
var online=args[1]=="online";
using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(60));
var token=timeout.Token;
var folder=Path.GetFullPath(args[1]);
ReleaseBulletin notice;
ReleaseDelta delta;
string patch,work,helper;
if(online){
    // Never update the operator's highest-seen or opened serial during a probe.
    using var http=new HttpClient(new HttpClientHandler{AllowAutoRedirect=false,UseCookies=false});
    using var response=await GitHubFeed.GetAsync(http,feed,"bulletin.json",null,token);
    response.EnsureSuccessStatusCode();
    using var body=await response.Content.ReadAsStreamAsync(token);
    var buffer=new byte[65537];
    int n=await body.ReadAtLeastAsync(buffer,buffer.Length,false,token);
    notice=ReleaseBulletin.Parse(buffer[..n],DateTimeOffset.UtcNow.ToUnixTimeSeconds(),0);
    Console.WriteLine("Public bulletin "+notice.Latest);
    var (d,json)=(await client.CheckAsync(token,notice))??throw new Exception("no offer");
    delta=d;
    work=await client.PrepareAsync(json,new Progress<long>(n=>Console.WriteLine("progress "+n)),token);
    patch=Path.Combine(work,"package.delta");
    helper=Path.Combine(work,"TranslatorLab.Updater.dll");
}else{
    notice=ReleaseBulletin.Parse(File.ReadAllBytes(Path.Combine(folder,"bulletin.json")),DateTimeOffset.UtcNow.ToUnixTimeSeconds(),0);
    var manifest=File.ReadAllBytes(Path.Combine(folder,version+".json"));
    var offer=notice.Offers[version];
    if(offer.Manifest!=Convert.ToHexString(SHA256.HashData(manifest)).ToLowerInvariant()||offer.Index!=UpdateProtocol.Hash(Path.Combine(root,UpdateProtocol.Checksums)))throw new Exception("wrong manifest");
    delta=UpdateProtocol.Read(manifest,version);
    if(delta.Index!=offer.Index)throw new Exception();
    UpdateClient.PinnedFiles(root,delta.Index);
    work=Directory.CreateDirectory(Path.Combine(root,".update-"+Guid.NewGuid().ToString("N"))).FullName;
    patch=Path.Combine(folder,delta.Hash+".delta");
    helper=Path.Combine(root,"app/TranslatorLab.Updater.dll");
}
if(delta.To!=args[3]||delta.To!=notice.Latest||UpdateProtocol.Hash(patch)!=delta.Hash||new FileInfo(patch).Length!=delta.Size)throw new Exception("bad patch");
Console.WriteLine($"Signed {delta.From} to {delta.To} {delta.Size} bytes");
var marker=Path.Combine(root,"Library","keep.txt");
Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
File.WriteAllText(marker,"keep");
var models = Path.Combine(root,"resources/offline/runtime/models");
var model = Path.Combine(models, Directory.Exists(Path.Combine(models,"hy-mt3")) ? "hy-mt3" : "hy-mt2",
    "fixture.gguf.part");
File.WriteAllText(model,"partial");
var install=Assembly.LoadFrom(helper).GetType("Program")!.GetMethods(BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Public).Single(m=>m.Name.Contains("g__Install"));
using var stream=File.OpenRead(patch);
install.Invoke(null,new object[]{root,work,stream});
if(File.ReadAllText(marker)!="keep"||File.ReadAllText(model)!="partial")throw new Exception();
Console.WriteLine("Installed. User data and partial model preserved.");
