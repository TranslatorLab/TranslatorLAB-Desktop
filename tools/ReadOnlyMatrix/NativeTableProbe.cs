using EnCn.LiveTranslator.App;
using System.IO.Compression;
using System.Text;

internal static class NativeTableProbe
{
    private sealed class Model:ITranslationProvider,ITranslationProviderCapacity
    {
        public string DisplayName=>"matrix";
        public int MaximumBatchItems=>30;
        public long MaximumBatchUtf8Bytes=>12000;
        public int Calls,Requests;
        public TimeSpan MinimumRequestInterval(AppSettings settings)=>TimeSpan.Zero;
        public Task<IReadOnlyDictionary<string,string>> TranslateAsync(IReadOnlyList<TranslationRequestItem> items,
            AppSettings settings,Action<TranslationRequestProgress>? progress,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if(items.Count>30 || items.Count>1 && items.Sum(i=>Encoding.UTF8.GetByteCount(i.Text))>12000)
                throw new InvalidDataException();
            Calls++;
            Requests+=items.Count;
            var plan=OfflineTextPlan.Create(items,sourceLanguage:"en",targetLanguage:"zh-CN");
            return Task.FromResult<IReadOnlyDictionary<string,string>>(plan.Restore(plan.Texts.Select(_=>"模拟译文").ToArray()));
        }
    }

    // No project files or translations are staged on disk. Use a fake model
    // with the production token split/restore, native renderer and review reader.
    private static async Task<int> Switch(Dictionary<string,string> sample,CancellationToken token)
    {
        string? python=Environment.GetEnvironmentVariable("TL_MATRIX_PYTHON");
        if (string.IsNullOrEmpty(python)) return 0;
        if (!Path.IsPathFullyQualified(python)) throw new InvalidOperationException();
        var start=new System.Diagnostics.ProcessStartInfo(python)
        {
            UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,
            RedirectStandardOutput=true,RedirectStandardError=true,StandardInputEncoding=new UTF8Encoding(false)
        };
        start.ArgumentList.Add("-B");
        start.ArgumentList.Add("-E");
        start.ArgumentList.Add(Path.GetFullPath("tests/bridge/standalone_memory_probe.py"));
        using var proc=System.Diagnostics.Process.Start(start)!;
        using var stop=CancellationTokenSource.CreateLinkedTokenSource(token);
        stop.CancelAfter(TimeSpan.FromSeconds(15));
        try
        {
            var output=proc.StandardOutput.ReadToEndAsync(stop.Token);
            var error=proc.StandardError.ReadToEndAsync(stop.Token);
            await proc.StandardInput.WriteAsync(System.Text.Json.JsonSerializer.Serialize(sample).AsMemory(),stop.Token);
            proc.StandardInput.Close();
            await proc.WaitForExitAsync(stop.Token);
            await error;
            if(proc.ExitCode!=0 || !int.TryParse(await output,out int count) || count!=sample.Count)
                throw new InvalidDataException("Standalone language switch failed.");
            return count;
        }
        finally
        {
            if(!proc.HasExited)proc.Kill(true);
        }
    }

    internal static async Task<object> Verify(CreatorRenPy.ProjectScan scan,CancellationToken token)
    {
        var originals=scan.Lines.Keys;
        var buttons=scan.ResolveButtons("en","zh-CN");
        int keyLines=0,pauseLines=0,wholeCandidates=0,fixedMenus=0;
        int whitespace=0,collisions=0,skipped=0,unchanged=0,format=0,invalid=0;
        int control=0,capacity=0,rawSyntax=0,other=0;
        var canonical=new HashSet<string>(StringComparer.Ordinal);
        var table=new Dictionary<string,string>(StringComparer.Ordinal);
        var model=new Model();
        var batch=new CreatorBatch(CreatorFormat.RenPyProject,new AppSettings{SourceLanguage="en",TargetLanguage="zh-CN"},model,new(),TextWriter.Null,null);
        var pending=originals.Where(x=>!buttons.ContainsKey(x)).Select(CreatorRenPy.PrepareForTranslation).Where(p=>p!=null).Select(p=>p!.Text);
        await batch.PrepareAsync(pending,token);
        int calls=model.Calls;
        await batch.PrepareAsync(pending,token);
        if(calls!=model.Calls)throw new InvalidDataException();
        foreach(var original in originals)
        {
            token.ThrowIfCancellationRequested();
            if(original.Trim()!=original)whitespace++;
            if(!canonical.Add(TextIdentity.Canonicalize(original)))collisions++;
            var p=RenPyTextProtector.Protect(original,renPySyntax:true);
            if(p.Tokens.Count>0)format++;
            if(CreatorRenPySentence.Eligible(p))
            {
                var sentence=CreatorRenPySentence.Create(p.Text);
                if(sentence.Restore(sentence.Masked)!=p.Text ||
                    sentence.Restore(sentence.Masked.Replace("⟦0⟧",""))!=null)
                    throw new InvalidDataException("Variable round trip failed.");
                wholeCandidates++;
            }
            if(CreatorRenPyContext.TryCreate(p) is {} context)
            {
                if(context.Keys.Length>0)
                {
                    var folded=context.Input[CreatorRenPyContext.KeyPrefix.Length..];
                    var plan=CreatorRenPySentence.Create(folded);
                    if(plan.Restore(plan.Masked)!=folded || context.Expand(folded)!=p.Text ||
                       plan.Restore(plan.Masked.Replace("⟦0⟧",""))!=null)
                        throw new InvalidDataException("Invalid key projection.");
                    keyLines++;
                }
                else
                {
                    var pause=new CreatorRenPySentence(CreatorRenPyContext.PauseMask(p.Text),[],p.Text);
                    if(pause.Restore(pause.Masked)!=p.Text)
                        throw new InvalidDataException("Invalid pause projection.");
                    if(pause.Restore(pause.Masked.Replace("…",""))!=null)
                        throw new InvalidDataException("Pause loss.");
                    pauseLines++;
                }
            }
            string? translated;
            if(buttons.TryGetValue(original,out var value))
            {
                if(!scan.SystemButtons.Contains(original) || !CreatorReview.Safe(original,value))
                    throw new InvalidDataException("Invalid fixed menu.");
                translated=value;
                fixedMenus++;
            }
            else translated=await CreatorRenPy.TranslateCheckedAsync(original,batch.Translate,token,false);
            if(translated==null)
            {
                skipped++;
                if(original.Any(c=>char.IsControl(c) && c is not ('\n' or '\t')))control++;
                else if(original.Length>8192 || p.Tokens.Count>128)capacity++;
                else if(p.Text.IndexOfAny(['[','{'])>=0 || !RenPyTextProtector.HasSameRenPyControls(original,original))rawSyntax++;
                else other++;
                continue;
            }
            if(translated==original){unchanged++;continue;}
            if(!CreatorReview.Safe(original,translated)){invalid++;continue;}
            table.Add(original,translated);
        }
        int matched=0,decoded=0,switched=0,blocked=0;
        if(table.Count!=0)
        {
            const string lang="live_translator_schinese";
            var bytes=RenPyNativeTranslationStore.CreatorTable("en","zh-CN",lang,table,token);
            using var data=new MemoryStream();
            using(var zip=new ZipArchive(data,ZipArchiveMode.Create,true))
            {
                using (var shortcut=zip.CreateEntry("game/zz_translatorlab_switch.rpy").Open())
                    shortcut.Write(Encoding.UTF8.GetBytes(RenPyNativePackageService.StandaloneSwitch));
                using var file=zip.CreateEntry($"game/tl/{lang}/live_translator/strings.rpy",CompressionLevel.NoCompression).Open();
                file.Write(bytes);
            }
            data.Position=0;
            var review=CreatorReview.Load(data,token);
            var sample=review.Rows.Take(10).ToDictionary(r=>r.Original,r=>r.Value,StringComparer.Ordinal);
            switched=await Switch(sample,token);
            foreach(var row in review.Rows)
            {
                token.ThrowIfCancellationRequested();
                if(table.TryGetValue(row.Original,out var expected) && expected==row.Value)matched++;
                if(RenPyTextProtector.HasSameRenPyControls(row.Original,row.Value+"{w=9}"))
                    throw new InvalidDataException("Unexpected Ren'Py control accepted.");
                blocked++;
            }
            using var raw=new StringReader(Encoding.UTF8.GetString(bytes));
            while(raw.ReadLine() is {} line)
            {
                if(!line.StartsWith("    old ",StringComparison.Ordinal))continue;
                var source=CreatorRenPy.Unquote(line[9..^1]);
                var target=CreatorRenPy.Unquote(raw.ReadLine()![9..^1]);
                if(source!=null && table.TryGetValue(source,out var value) && value==target)decoded++;
            }
        }
        return new{keyLines,pauseLines,wholeCandidates,fixedMenus,blocked,switched,calls=model.Calls,requests=model.Requests,control,capacity,rawSyntax,other,whitespace,collisions,format,skipped,unchanged,invalid,written=table.Count,matched,decoded};
    }
}
