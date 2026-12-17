using EnCn.LiveTranslator.App;
using EnCn.LiveTranslator.BrowserHost;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

// No game processes, game code, network, game copies, writes or persistent text caches.
// Use one aggregate record per installation. Input is an explicit local root.
if(args.Length==0)throw new ArgumentException("Directory required.");
var root=Path.GetFullPath(args[0]);
static string Id(string path)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant())))[..8];
static bool Safe(FileSystemInfo item)=>!item.Attributes.HasFlag(FileAttributes.ReparsePoint);
var skipped=new HashSet<string>(["lib","renpy","cache","saves","save","saved","node_modules",".git","LiveTranslatorData","userdata","user data","__pycache__"],StringComparer.OrdinalIgnoreCase);
var stack=new Stack<DirectoryInfo>();
stack.Push(new(root));
while(stack.TryPop(out var dir))
{
    if(!Safe(dir))continue;
    var id=Id(dir.FullName);
    FileSystemInfo[] entries;
    try{entries=dir.EnumerateFileSystemInfos().Where(Safe).ToArray();}
    catch(IOException){Console.WriteLine(JsonSerializer.Serialize(new{id,issue="io"}));continue;}
    var names=entries.Select(f=>f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var exe=entries.OfType<FileInfo>().Where(f=>f.Extension.Equals(".exe",StringComparison.OrdinalIgnoreCase)).ToArray();
    var family=names.Contains("game") && names.Contains("renpy")?"RenPy":
        names.Contains("UnityPlayer.dll")?"Unity":
        names.Contains("www") && names.Contains("Game.exe")?"RpgMaker":
        exe.Length!=0?"other":"";
    foreach(var sub in entries.OfType<DirectoryInfo>().OrderByDescending(d=>d.Name))
        if(!skipped.Contains(sub.Name) && !(family=="RenPy" && sub.Name.Equals("game",StringComparison.OrdinalIgnoreCase)))stack.Push(sub);
    if(args.Length>1 && !args.Skip(1).Contains(id,StringComparer.OrdinalIgnoreCase))continue;
    if(Environment.GetEnvironmentVariable("TL_MATRIX_COMPARE")=="1")
    {
        if(family=="RenPy")
        {
            using var limit=new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var comparison=await RenPyLiveProbe.CompareProject(dir.FullName,limit.Token);
            Console.WriteLine(JsonSerializer.Serialize(new{id,comparison}));
        }
        continue;
    }
    foreach(var file in entries.OfType<FileInfo>().Where(f=>f.Extension.Equals(".html",StringComparison.OrdinalIgnoreCase) && f.Length<=64*1024*1024))
        await AuditHtml(file);
    if(family=="" || args.Length>1 && !args.Skip(1).Contains(id,StringComparer.OrdinalIgnoreCase))continue;
    using var stop=new CancellationTokenSource(TimeSpan.FromMinutes(3));
    string engine="Unknown",problem="";
    int transformed=0; string mode="preflight";int count=0,skips=0,ok=0,unsafeText=0,errors=0,empty=0,oversize=0,syntax=0;
    GameInfo? info=null;
    foreach(var f in exe.OrderByDescending(f=>f.Length))
    {
        try{info=GameDetector.Detect(f.FullName);break;}
        catch(Exception ex) when(ex is not OutOfMemoryException){problem=ex.GetType().Name;}
    }
    if(info!=null){engine=info.Engine.ToString();problem="";}
    object? live=null;
    var rows=new List<string>(); int malformed=0; object? probe=null, readback=null;
    void Exercise(string text)
    {
        count++;
        if(rows.Count<10 && Regex.IsMatch(text,"^[a-zA-Z][a-zA-Z ,.!?'-]{4,140}$") && !rows.Contains(text))rows.Add(text);
        if(text.Length>8192){oversize++;return;}
        try
        {
            var p=RenPyTextProtector.Protect(text,rpgMakerSyntax:engine.StartsWith("RpgMaker"),renPySyntax:family=="RenPy");
            if(RenPyTextProtector.Restore(p.Text,p)!=text){syntax++;if(!RenPyTextProtector.HasSameRenPyControls(text,text))malformed++;return;}
            
            {
                var req=new TranslationRequestItem("m","dialogue",p.Text,ProtectedPlaceholderPrefix:p.PlaceholderPrefix);
                var plan=OfflineTextPlan.Create([req],sourceLanguage:"en",targetLanguage:"zh-CN");
                var restored=plan.Restore(plan.Texts.Select(_=>"模拟译文").ToArray());
                if(!restored.TryGetValue("m",out var msg) || RenPyTextProtector.Restore(msg,p)==null){unsafeText++;return;}
            }
            ok++;
        }
        catch(Exception ex) when(ex is not OutOfMemoryException){errors++;problem=ex is TranslationProviderException tp?tp.ErrorCode:ex.GetType().Name;}
    }
    try
    {
        if(family=="RenPy")
        {
            mode="creator";
            if(Environment.GetEnvironmentVariable("TL_MATRIX_LIVE")=="1")
                live=RenPyLiveProbe.Verify(dir.FullName,stop.Token);
            var scan=await CreatorRenPy.ScanProjectAsync(dir.FullName,stop.Token);
            empty=scan.Report.ToString().Split('\n').Count(l=>l.Contains(": no supported"));
            skips=scan.Report.ToString().Split('\n').Count(l=>l.Contains(": skipped") || l.Contains(": no supported"));
            foreach(var text in scan.Lines.Keys)Exercise(text);
            if(Environment.GetEnvironmentVariable("TL_MATRIX_NATIVE")=="1")
                readback=await NativeTableProbe.Verify(scan,stop.Token);
        }
        else if(info?.Engine is GameEngineKind.UnityMono or GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz)
        {
            mode="catalog";
            var scanner=new GameTextCatalogScanner(runtimeData:Path.Combine(AppContext.BaseDirectory,"no-misses"));
            var entriesFound=await scanner.ScanAsync(info,stop.Token);
            skips=(int)scanner.SkippedItemCount;
            foreach(var entry in entriesFound)Exercise(entry.Text);
            if(info.Engine is GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz)
            {
                (transformed,readback)=await RpgProbe.Verify(dir.FullName,stop.Token);
            }
            else if(info.Engine==GameEngineKind.UnityMono && Environment.GetEnvironmentVariable("TL_MATRIX_MONO") is {Length:>0} runtime)
                (transformed,readback)=await MonoProbe.Verify(info,runtime,stop.Token);
        }
        else if(info==null && exe.Length==1 && exe[0].Name.Equals("GameusQuestEditor.exe",StringComparison.OrdinalIgnoreCase)
            && dir.Name.Equals("www",StringComparison.OrdinalIgnoreCase) && dir.Parent is {} parent &&
            File.Exists(Path.Combine(parent.FullName,"Game.exe")) && Safe(new FileInfo(Path.Combine(parent.FullName,"Game.exe"))) &&
            GameDetector.Detect(Path.Combine(parent.FullName,"Game.exe")) is {Engine:GameEngineKind.RpgMakerMv} owner &&
            owner.DataDirectory.Equals(Path.Combine(dir.FullName,"data"),StringComparison.OrdinalIgnoreCase))
        {
            engine="RpgMakerMv";
            mode="nested-editor-data";
            problem="";
            live=new{owner=Id(parent.FullName),editorRejected=true};
            (transformed,readback)=await RpgProbe.Verify(dir.FullName,stop.Token);
        }
        else if(family=="Unity" && names.Contains("GameAssembly.dll"))
        {
            mode="il2cpp-assets";
            var scanner=new GameTextCatalogScanner();
            var list=new List<CatalogEntry>();
            foreach(var d in entries.OfType<DirectoryInfo>().Where(f=>f.Name.EndsWith("_Data",StringComparison.OrdinalIgnoreCase)))
                scanner.ScanUnityAssetsOnly(dir.FullName,d.FullName,list,stop.Token);
            foreach(var item in list)Exercise(item.Text);
            var captionSource=exe.Select(f=>CaptionRoute.Find(f.FullName)?.Unity).FirstOrDefault(x=>x!=null);
            if(captionSource!=null)
            {
                var catalog=captionSource.Read(stop.Token);
                int tried=0,corrected=0,changed=0,wrong=0;
                foreach(var sentence in list.Select(x=>x.Text).Distinct().Where(x=>x.Length is >=16 and <=100))
                {
                    if(tried>=500)break;
                    var n=sentence.IndexOfAny(['I','l']);
                    if(n<0 || !sentence.Contains(' ') || !sentence.All(ch=>char.IsAsciiLetter(ch) || " ,.'!?-".Contains(ch)))continue;
                    tried++;
                    var damaged=sentence[..n]+"|"+sentence[(n+1)..];
                    var result=catalog.Resolve(damaged);
                    if(result==sentence)corrected++;
                    else if(result!=damaged)wrong++;
                    if(catalog.Resolve(sentence)!=sentence)changed++;
                }
                readback=new{catalog.Count,tried,corrected,changed,wrong,captionOnly=info==null};
                if(Environment.GetEnvironmentVariable("TL_MATRIX_VIEWER") is {Length:>0} viewer)
                    (transformed,live)=await CaptionPackProbe.Verify(captionSource,viewer,stop.Token);
#if OCR_AUDIT
                var render=list.Select(entry=>entry.Text).Where(t=>t.Length is >=12 and <=56 &&
                    t.Contains(' ') && t.All(ch=>char.IsAsciiLetter(ch)||" ,.'!?-".Contains(ch))).Distinct();
                probe=await ScreenSample.Test(render,catalog);
#endif
                if(info==null){engine="UnityIl2CppCaptions";problem="";}
            }
            skips=(int)scanner.SkippedItemCount;
        }
        else if(info?.Engine==GameEngineKind.Godot)
        {
            var pack=GodotGameAdapter.PackPath(info.ExecutablePath)??info.ExecutablePath;
            mode=pack==info.ExecutablePath?"embedded-csv":"sidecar-csv";
            using var draft=new MemoryStream();
            transformed=await CreatorCsv.ExportToStreamAsync(info.ExecutablePath,draft,"en","de",
                (text,_)=>{
                    Exercise(text);
                    return Task.FromResult("Simulation "+text.Trim());
                },stop.Token);
            draft.Position=0;
            using var archive=new System.IO.Compression.ZipArchive(draft);
            readback=GodotProbe.Verify(pack,archive,transformed,stop.Token);
            live=await GodotProbe.VerifyBatch(info.ExecutablePath,archive,transformed,stop.Token);
        }
        else
        {
            mode="synthetic-only";
            var route=exe.Select(f=>CaptionRoute.Find(f.FullName)).FirstOrDefault(r=>r!=null);
            if(route!=null)
            {
                engine=route.Label+"Captions";problem="";
                if(route.Source is {} source && source.VisibleLines(stop.Token) is {Count:>0} texts)
                {
                    mode=route.Label.ToLowerInvariant()+"-static";
                    var index=source.Read(stop.Token);
                    int corrected=0,wrong=0;
                    foreach(var text in texts)
                    {
                        Exercise(text);
                        int i=text.IndexOfAny(['I','l']);
                        if(i<0 || text.Length<16 || !text.Contains(' '))continue;
                        var damaged=text[..i]+"|"+text[(i+1)..];
                        var result=index.Resolve(damaged);
                        if(result==text)corrected++;
                        else if(result!=damaged)wrong++;
                    }
                    if(wrong!=0 || corrected==0)throw new InvalidDataException("Caption correction failed.");
                    live=new{indexed=index.Count,corrected,wrong};
#if OCR_AUDIT
                    probe=await ScreenSample.Test(texts.Where(t=>t.Contains(' ') && t.All(ch=>char.IsAsciiLetter(ch) || " ,.'!?-".Contains(ch))),index);
#endif
                    if(Environment.GetEnvironmentVariable("TL_MATRIX_VIEWER") is {Length:>0} viewer)
                        (transformed,readback)=await CaptionPackProbe.Verify(source,viewer,stop.Token);
                }
                else if(Environment.GetEnvironmentVariable("TL_MATRIX_VIEWER") is {Length:>0} runtime)
                    (transformed,live)=await CaptionPackProbe.VerifyScreen(route,runtime,stop.Token);
            }
            if(mode=="synthetic-only")foreach(var sample in new[]{"Hello, player!","Continue","Save","[player] left.","{i}Go back{/i}"})Exercise(sample);
        }
#if OCR_AUDIT
        if(mode!="synthetic-only" && probe==null)probe=await ScreenSample.Test(rows);
#else
        probe=await BridgeProbe.Run(family,rows);
#endif
    }
    catch(Exception ex) when(ex is not OutOfMemoryException)
    {
        problem=ex.GetType().Name+":"+Id(ex.Message);
        errors++;
    }
    Console.WriteLine(JsonSerializer.Serialize(new{id,family,engine,mode,transformed,count,ok,unsafeText,skips,empty,oversize,syntax,malformed,probe,readback,live,errors,problem}));
}

static async Task AuditHtml(FileInfo file)
{
    await Task.CompletedTask;
    object? probe=null;
#if OCR_AUDIT
    var rows=new List<string>();
#endif
    var html=File.ReadAllText(file.FullName);
    if(!html.Contains("<tw-storydata",StringComparison.OrdinalIgnoreCase))return;
    int count=0,ok=0,errors=0;
    foreach(Match passage in Regex.Matches(html,@"<tw-passagedata\b([^>]*)>(.*?)</tw-passagedata>",RegexOptions.Singleline|RegexOptions.IgnoreCase,TimeSpan.FromSeconds(4)))
    {
        if(Regex.IsMatch(passage.Groups[1].Value,@"\b(?:script|stylesheet|widget|StoryInit)\b",RegexOptions.IgnoreCase))continue;
        var body=System.Net.WebUtility.HtmlDecode(passage.Groups[2].Value);
        if(body.Contains("<<script",StringComparison.OrdinalIgnoreCase) || body.Contains("<script",StringComparison.OrdinalIgnoreCase))continue;
        var plain=Regex.Replace(body,@"<<.*?>>|<[^>]*>|\[\[.*?\]\]","\n",RegexOptions.Singleline,TimeSpan.FromMilliseconds(500));
        foreach(var text in plain.Split('\n',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries))
        {
            if(text.Length>3000 || !text.Any(char.IsLetter))continue;
            count++;
#if OCR_AUDIT
            if(rows.Count<10 && Regex.IsMatch(text,"^[a-zA-Z][a-zA-Z ,.!?'-]{4,55}$") && !rows.Contains(text))rows.Add(text);
#endif
            try
            {
                var batch=new BrowserTextBatch([new BrowserText("test",text)],new BrowserOptions(),_=>{});
                var result=batch.Finish(batch.Texts.Select(_=>"模拟译文").ToArray());
                if(result.Items.ContainsKey("test"))ok++;else errors++;
            }
            catch(TranslationProviderException){errors++;}
        }
    }
#if OCR_AUDIT
    probe=await ScreenSample.Test(rows);
#endif
    object? readback=null;
    if(Environment.GetEnvironmentVariable("TL_MATRIX_TWINE")=="1")
    {
        try {readback=await TwineProbe.Verify(file,CancellationToken.None);}
        catch(Exception e) when(e is not OutOfMemoryException){errors++;readback=new{failure=e.GetType().Name};}
    }
    Console.WriteLine(JsonSerializer.Serialize(new{id=Id(file.FullName),probe,readback,family="HTML",engine="Twine",mode="browser-fragment",count,ok,errors}));
}
