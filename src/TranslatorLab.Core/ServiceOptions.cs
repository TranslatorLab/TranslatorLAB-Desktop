namespace TranslatorLab.Adapters;

// Only send model-specific fields to documented presets. An edited model
// or compatible endpoint keeps its own defaults unless explicitly opted in.
internal sealed record ServiceOptions(string Id, string Model, string? Effort, bool Fast)
{
    internal static bool Preset(string id,string model) => id=="codex" ||
        OnlineServices.All.Any(s=>s.Id==id && s.DefaultModel==model);
    internal static bool Priority(string id,string model) =>
        Preset(id,model) && id is "codex" or "grok" or "gemini";

    internal static string[] Levels(string id,string model) => !Preset(id,model)
        ? ["default","low","medium","high"] : id switch
        {
            "codex" or "grok" => ["low","medium","high","xhigh"],
            "claude" => ["low","medium","high","xhigh","max"],
            "deepseek" or "ark" => ["none","low","medium","high","max"],
            "gemini" => ["minimal","low","medium","high"],
            _ => ["none","low","medium","high","xhigh"]
        };

    internal bool Messages => Id=="claude" && Preset(Id,Model);
    internal void Validate(string url,string model)
    {
        if (Model!=model || (Id!="custom" && !OnlineServices.All.Any(x=>x.Id==Id && x.BaseUrl==url)) ||
            !Levels(Id,Model).Contains(Effort??"default") || (Fast && !Priority(Id,Model)))
            throw new ArgumentException("Invalid service options.");
    }

    internal void Apply(Dictionary<string,object> body)
    {
        if(Fast)body["service_tier"]="priority";
        if(Effort is null or "default")return;
        if(Messages)
        {
            body["output_config"]=new {effort=Effort};
            return;
        }
        if(Preset(Id,Model) && Id is "deepseek" or "ark")
        {
            body["thinking"]=new {type=Effort=="none"?"disabled":"enabled"};
            if(Effort=="none")return;
        }
        body["reasoning_effort"]=Effort;
    }
}
