using System.Diagnostics;
using EnCn.LiveTranslator.App;
using System.Text;
using System.Text.Json;
using EnCn.LiveTranslator.UnityPlugin;

internal static class BridgeProbe
{
    // Only invoke trusted interpreter paths supplied by the developer. Game strings
    // travel over anonymous pipes, never on the command line or in error reports.
    public static async Task<object?> Run(string family, List<string> rows)
    {
        const string target="模拟译文";
        int missing=0;int real=rows.Count, applied=0, guarded=0;
        rows.Add("A test sentence for the translator.");
        if(family=="Unity")
        {
            foreach(var row in rows)
            {
                var now=DateTime.UtcNow;
                var adapter=new UiToolkitTextAdapter((_,s)=>s==row?target:null!,_=>true,(_,_)=>{},(_,_,_)=>{},now:()=>now);
                var label=new Label{text=row};
                adapter.Attached(label);
                if(label.text==target)applied++;
                label.text="__advanced__";
                now+=TimeSpan.FromSeconds(1);
                adapter.Refresh();
                if(label.text=="__advanced__")guarded++;
            }
        }
        else
        {
            bool py=family=="RenPy";
            if(!py && family!="RpgMaker")return null;
            string? runtime=Environment.GetEnvironmentVariable(py?"TL_MATRIX_PYTHON":"TL_MATRIX_NODE");
            if(string.IsNullOrEmpty(runtime))return null;
            if(!Path.IsPathFullyQualified(runtime))throw new InvalidOperationException();
            var start=new ProcessStartInfo(runtime){
                UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,
                RedirectStandardOutput=true,RedirectStandardError=true,
                StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8};
            start.Environment.Remove("NODE_OPTIONS");
            start.Environment.Remove("NODE_PATH");
            if(py){start.ArgumentList.Add("-B");start.ArgumentList.Add("-E");}
            start.ArgumentList.Add(Path.GetFullPath(py?"tests/bridge/renpy_memory_probe.py":"tests/bridge/rpgmaker_memory_probe.js"));
            var samples=rows.Select(text=>new{kind="dialogue",text});
            var entries=rows.Select(text=>TranslationCache.Key("en","zh-CN","dialogue",text)).Distinct().ToDictionary(key=>key,_=>target);
            using var proc=Process.Start(start)!;
            using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                var output=proc.StandardOutput.ReadToEndAsync(stop.Token);
                var error=proc.StandardError.ReadToEndAsync(stop.Token);
                await proc.StandardInput.WriteAsync(JsonSerializer.Serialize(new{samples,entries,sourceLanguage="en",targetLanguage="zh-CN"}).AsMemory(),stop.Token);
                proc.StandardInput.Close();
                await proc.WaitForExitAsync(stop.Token);
                await error;
                if(proc.ExitCode!=0)throw new InvalidOperationException("Bridge probe failed");
                using var result=JsonDocument.Parse(await output);
                var trace=result.RootElement.GetProperty("trace");
                if(trace.GetArrayLength()!=rows.Count)throw new InvalidDataException();
                foreach(var item in trace.EnumerateArray())
                {
                    if(item.GetProperty("translation").ValueKind==JsonValueKind.Null)missing++;
                    var original=item.GetProperty("text").GetString()!;
                    var expected=py?target+original[original.TrimEnd().Length..]:target;
                    if(item.GetProperty("displayed").GetString()==expected &&
                       (!py || item.GetProperty("originalParameterPreserved").GetBoolean() && item.GetProperty("rendered").GetString()==expected))applied++;
                    if(item.GetProperty("lateBindingRejected").GetBoolean())guarded++;
                }
            }
            finally{if(!proc.HasExited)proc.Kill();}
        }
        return new{real,missing,total=rows.Count,applied,guarded};
    }
    private sealed class Label {public string text {get;set;}="";}
}
