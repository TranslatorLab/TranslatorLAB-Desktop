using System.Text;

namespace EnCn.LiveTranslator.App;

internal static partial class CreatorRenPy
{
    // SDK translation/dialogue.py writes five fields for --strings, six for dialogue.
    // Do not send the speaker, filename or script column to a provider or to review.
    internal static async Task<ProjectScan> ScanDialogueAsync(string path,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var file=new FileInfo(path);
        ValidateParents(file.Directory!);
        if(!file.Extension.Equals(".tab",StringComparison.OrdinalIgnoreCase) ||
            file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("Expected a regular Ren'Py dialogue.tab file.");
        await using var stream=file.OpenRead();
        if(stream.Length is <=0 or >64*1024*1024)throw new InvalidDataException("Invalid dialogue table size.");
        using var reader=new StreamReader(stream,new UTF8Encoding(false,true),false);
        const string header="Identifier\tCharacter\tDialogue\tFilename\tLine Number";
        var first=(await reader.ReadLineAsync(token).ConfigureAwait(false))?.TrimStart('\uFEFF');
        if(first!=header && first!=header+"\tRen'Py Script")
            throw new InvalidDataException("Expected the Ren'Py SDK dialogue.tab header.");
        var lines=new Dictionary<string,string>(StringComparer.Ordinal);
        var locations=new Dictionary<string,List<string>>(StringComparer.Ordinal);
        int row=1,duplicates=0;
        while(await reader.ReadLineAsync(token).ConfigureAwait(false) is {} raw)
        {
            token.ThrowIfCancellationRequested();
            row++;
            if(raw.Length==0)continue;
            if(row>500001 || raw.Length>65536)throw new InvalidDataException("Dialogue table limit exceeded.");
            var fields=raw.Split('\t',6);
            if(fields.Length<5 || !int.TryParse(fields[4],System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,out _))
                throw new InvalidDataException($"Malformed dialogue.tab row {row}.");
            var text=fields[0]=="<menu caption>"?fields[2]:DecodeDialogue(fields[2],row);
            if(string.IsNullOrWhiteSpace(text))continue;
            if(text.Length>8192 || text.Any(ch=>char.IsControl(ch) && ch!='\n' && ch!='\t'))
                throw new InvalidDataException($"Unsupported dialogue.tab row {row}.");
            var where=$"dialogue.tab:{row}";
            if(lines.TryAdd(text,where))
            {
                if(lines.Count>250000)throw new InvalidDataException("Too many distinct strings.");
                locations.Add(text,[where]);
            }
            else
            {
                duplicates++;
                if(locations[text].Count<5)locations[text].Add(where);
            }
        }
        if(lines.Count==0)throw new InvalidDataException("No dialogue in the SDK table.");
        return new(lines,locations,new StringBuilder($"TranslatorLAB | Ren'Py SDK dialogue.tab\nDistinct: {lines.Count} | Repeated: {duplicates}\n"),new(StringComparer.Ordinal));
    }

    private static string DecodeDialogue(string value,int row)
    {
        if(!value.Contains('\\'))return value;
        var text=new StringBuilder(value.Length);
        for(int i=0;i<value.Length;i++)
        {
            if(value[i]!='\\'){text.Append(value[i]);continue;}
            if(++i==value.Length)throw new InvalidDataException($"Incomplete escape on row {row}.");
            text.Append(value[i] switch {
                '\\'=>'\\','t'=>'\t','n'=>'\n',
                _=>throw new InvalidDataException($"Export dialogue.tab without --escape. Row {row}.")
            });
        }
        return text.ToString();
    }
}
