using System.Text.RegularExpressions;

namespace TranslatorLab.App;

internal static class GitHubFeed
{
    internal static Uri Parse(string address)
    {
        var match=Regex.Match(address.Trim(),@"\Ahttps://github\.com/([A-Za-z0-9][A-Za-z0-9-]{0,38})/([A-Za-z0-9_.-]{1,100})/?\z");
        if(!match.Success || match.Groups[2].Value is "." or "..")
            throw new InvalidDataException("Expected https://github.com/OWNER/REPO");
        return new Uri(match.Value.TrimEnd('/')+"/");
    }

    internal static Uri Asset(Uri repo,string name,string? version)
    {
        Parse(repo.AbsoluteUri);
        if(repo.AbsoluteUri=="https://github.com/TranslatorLab/Models/" && name=="catalog.json" && version==null)
            return new Uri(repo,"releases/latest/download/catalog.json");
        if(repo.AbsoluteUri=="https://github.com/TranslatorLab/Glossary/")
        {
            if(version==null && name=="glossary.json")return new Uri(repo,"releases/latest/download/glossary.json");
            if(version!=null && Regex.IsMatch(version,@"\A1\.[0-9]{1,5}\.[0-9]{1,5}\z") &&
               Regex.IsMatch(name,@"\A(?:[a-z]{2,3}|zh-CN|zh-TW)\.json\z"))return new Uri(repo,"releases/download/v"+version+"/"+name);
            throw new InvalidDataException("Invalid glossary asset.");
        }
        if(repo.AbsoluteUri=="https://github.com/TranslatorLab/Languages/")
        {
            if(version==null && name=="languages.json")return new Uri(repo,"releases/latest/download/languages.json");
            if(version!=null && Regex.IsMatch(version,@"\A1\.[0-9]{1,5}\.[0-9]{1,5}\z") &&
               Regex.IsMatch(name,@"\A(?:[a-z]{2,3}|menus)\.json\z"))return new Uri(repo,"releases/download/v"+version+"/"+name);
            throw new InvalidDataException("Invalid language asset.");
        }
        if(repo.AbsoluteUri=="https://github.com/TranslatorLab/TranslatorLAB-Desktop/" &&
           name=="TranslatorLAB-Windows-x64.zip" && version=="1.4.132")
            return new Uri(repo,"releases/download/v1.4.132/"+name);
        if(name is "repair.json" or "repair.bin" && version!=null &&
           Regex.IsMatch(version,@"\A[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z"))
            return new Uri(repo,"releases/download/v"+version+"/"+name);
        if(version==null && name=="bulletin.json")
            return new Uri(repo,"releases/latest/download/bulletin.json");
        if(version==null || !Regex.IsMatch(version,@"\A[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\z") ||
           !Regex.IsMatch(name,@"\A(?:[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}\.json|[0-9a-f]{64}\.delta)\z"))
            throw new InvalidDataException("Invalid release asset.");
        return new Uri(repo,"releases/download/v"+version+"/"+name);
    }

    internal static async Task<HttpResponseMessage> GetAsync(HttpClient http,Uri repo,string name,string? version,CancellationToken token,
        long? start=null,long? end=null)
    {
        var url=Asset(repo,name,version);
        for(int hop=0;hop<=4;hop++)
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,url);
            if(start.HasValue)request.Headers.Range=new System.Net.Http.Headers.RangeHeaderValue(start,end);
            var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,token);
            if((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            using(response)
            {
                var location=response.Headers.Location;
                if(location==null || !Uri.TryCreate(url,location,out var next) || next.Scheme!="https" ||
                   !next.IsDefaultPort || next.UserInfo!="" || next.Fragment!="")
                    throw new InvalidDataException("Unsafe redirect.");
                if(next.Host=="github.com")
                {
                    var prefix=repo.AbsolutePath+"releases/download/";
                    if(hop!=0 || version!=null || !next.AbsolutePath.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)
                       || !Regex.IsMatch(next.AbsolutePath[prefix.Length..],@"\Av[0-9]{1,5}\.[0-9]{1,5}\.[0-9]{1,5}/" + Regex.Escape(name) + @"\z"))
                        throw new InvalidDataException("Unexpected release redirect.");
                }
                else if(next.Host is not ("release-assets.githubusercontent.com" or "objects.githubusercontent.com" or "github-releases.githubusercontent.com"))
                    throw new InvalidDataException("Unexpected asset host.");
                url=next;
            }
        }
        throw new InvalidDataException("Too many redirects.");
    }
}
