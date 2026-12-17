namespace EnCn.LiveTranslator.App;

internal static partial class CreatorCsv
{
    // Unity frequently drops the source extension when serializing TextAssets.
    // Recognize display tables by schema, never by the number of commas alone.
    // Once recognized, malformed rows must not fall through as raw prose.
    internal static bool ReadUnityDisplayTable(string name,string text,CancellationToken token,
        Action<string,int,int> emit)
    {
        token.ThrowIfCancellationRequested();
        text=text.TrimStart('\uFEFF');
        int end=text.AsSpan().IndexOfAny('\r','\n');
        if(end is <=0 or >2048)return false;
        string header=text[..end];
        if(!header.Contains(','))return false;
        var fields=header.Split(',').Select(x=>x.Trim().Trim('"').ToLowerInvariant()).ToArray();
        var columns=new List<int>();
        string asset=Path.GetFileNameWithoutExtension(name);
        if(asset.Equals("Info",StringComparison.OrdinalIgnoreCase) && fields is ["key","value"] &&
            text.Contains("\nLangVersion,",StringComparison.Ordinal) && text.Contains("\nAuthor,",StringComparison.Ordinal))
            return true; // Localization metadata, never player-visible dialogue.
        if(asset.Equals("Interface",StringComparison.OrdinalIgnoreCase) ||
           asset.Equals("Subtitles",StringComparison.OrdinalIgnoreCase))
        {
            if(fields is ["","key","jpn(deletable)","value"])columns.Add(3);
            else
            {
                int key=fields[0]=="memo"?1:0;
                if(fields.Length<=key+1 || fields[key]!="key" || fields[key+1]!="value" ||
                    fields.Skip(key+2).Any(x=>x.Length!=0))return false;
                columns.Add(key+1);
            }
        }
        else if(fields[0]=="group" && fields.Contains("key") && fields.Contains("character") &&
            fields.Contains("voice") && fields.Contains("key_old") && fields.Contains("jpn"))
        {
            for(int i=0;i<fields.Length;i++)
                if(fields[i] is "jpn" or "eng")columns.Add(i);
        }
        else return false;
        if(text.Length>16777216 || columns.Count>2)return true;
        List<Row> rows;
        try {rows=Parse(text,',',token);}
        catch(InvalidDataException){return true;}
        for(int r=1;r<rows.Count;r++)
        {
            token.ThrowIfCancellationRequested();
            var row=rows[r].Fields;
            if(row.Length>fields.Length)continue;
            foreach(int i in columns)
                if(i<row.Length && !string.IsNullOrWhiteSpace(row[i].Value))
                    emit(row[i].Value,r+1,i);
        }
        return true;
    }
}
