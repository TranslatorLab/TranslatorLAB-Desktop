using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using TranslatorLab.Shared;

namespace TranslatorLab.App;

internal sealed record CatalogEntry(
    string Kind,
    string Text,
    string Context,
    string Source,
    string Node)
{
    // Keep playback locations and the existing context independent of
    // chapter boundaries. Entries with no metadata still load from v1 files.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int StoryChapter { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int StorySequence { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int ChoiceMenu { get; init; }
    // Local to one script. Zero denotes a catalog with no branch information.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int ChoiceFlow { get; init; }
}

internal sealed record CatalogScanDiagnostic(
    string Source,
    string Kind,
    string Reason,
    string? Node = null,
    long? SizeBytes = null);

/// <summary>
/// Builds a read-only, file-level catalog before a game is launched. Runtime
/// bridges still own dynamic/AST-only coverage and may feed misses back through
/// LiveTranslatorData/runtime-misses.tsv for the next catalog pass.
/// </summary>
internal sealed partial class GameTextCatalogScanner
{
    private const int CatalogSchemaVersion = 1;
    private const int MaximumTextFileBytes = 64 * 1024 * 1024;
    private const int MaximumCatalogTextChars = 64 * 1024;
    private const int MaximumReportedDiagnostics = 128;
    private const int MaximumDiagnosticSourceChars = 512;
    private const int MaximumUnityObjectBytes = 4 * 1024 * 1024;
    private const int MaximumRuntimeMissEncodedChars = 512 * 1024;
    private const string CibelleAssemblySha256 =
        "E15C925FC53A6496DD9555E935F73C4FBD2B2DA1194119517B931864A3A6E40F";

    private static readonly (string Kind, string Text, string Context)[] CibelleDynamicTemplates =
    [
        ("ui", "HP: {0}", "CibelleStatusGraphic.OnHPChanged"),
        ("ui", "HP: {0} / {1}", "CibelleStatusGraphic.OnHPChanged"),
        ("ui", "SP: {0}", "CibelleStatusGraphic.OnSPChanged"),
        ("ui", "SP: {0} / {1}", "CibelleStatusGraphic.OnSPChanged"),
        ("notification", "Gained {0} essence.", "CibelleStats.GainEssence"),
        ("notification", "Spent {0} essence.", "CibelleStats.SpendEssence"),
        ("notification", "Gained {0} skill points!", "CibelleStats.AddSkillPoints"),
        ("notification", "Acquired {0}!", "CibelleStats.AddEquipment"),
        ("notification", "Acquired new spell: {0}!", "CibelleStats.AddSpell"),
        ("notification", "Cibelle already knows {0}!", "CibelleStats.AddSpell"),
        ("name", "{0} the Bandit", "RandomEnemyNames.GenerateRandomName"),
        ("name", "{0} the {1} Bandit", "RandomEnemyNames.GenerateRandomName"),
        ("name", "{0} the Roughman", "RandomEnemyNames.GenerateRandomName"),
        ("name", "{0} the {1} Roughman", "RandomEnemyNames.GenerateRandomName"),
        ("name", "{0} the Orc", "RandomEnemyNames.GenerateRandomName"),
        ("name", "{0} the {1} Orc", "RandomEnemyNames.GenerateRandomName"),
        ("name", "{0} the Old Man", "RandomEnemyNames.GenerateRandomName"),
        ("name", "{0} the {1} Old Man", "RandomEnemyNames.GenerateRandomName"),
        ("name", "{0} the Goblin", "RandomEnemyNames.GenerateRandomName"),
        ("name", "{0} the {1} Goblin", "RandomEnemyNames.GenerateRandomName"),
        ("ui", "Cibelle takes <color=#E45656>{0}</color> damage!", "CibelleStats.ReduceHP"),
        ("ui", "{0} takes <color=#E45656>{1}</color> damage!", "EnStats.ReduceStam"),
        ("ui", "{0} attacks Cibelle!", "EnemyAttack.Cast"),
        ("ui", "{0} pulls on Cibelle's clothes!", "EnemyClothesPullSkill.Cast"),
        ("ui", "{0} assumes a defensive stance!", "EnemyDefensiveStance.Cast"),
        ("ui", "{0} kisses Cibelle!", "KissSkill.Cast"),
        ("ui", "{0} forcibly kisses Cibelle!", "KissSkill.Cast"),
        ("ui", "Cibelle detests the way {0} stares at her soft tits.", "BreastsStareSkill.Cast"),
        ("ui", "Cibelle grimaces as {0} gazes at her big tits!", "BreastsStareSkill.Cast"),
        ("ui", "Cibelle grimaces as {0} squeezes her tits!", "BreastGrabSkill.Cast"),
        ("ui", "Cibelle turns her head in shame as {0} stares at her tits!", "BreastsStareSkill.Cast"),
        ("ui", "Cibelle tries to turn her head away as {0} gives her a forceful kiss!", "KissSkill.Cast"),
        ("ui", "Cibelle is disgusted at {0}'s revolting caresses!", "KissSkill.Cast"),
        ("ui", "{0} grabs Cibelle roughly by the hair and forces her to her knees before him!", "IrrumatioSkill.Cast"),
        ("ui", "{0} grabs Cibelle's hair roughly and pulls her head up towards his throbbing cock!", "IrrumatioSkill.Cast"),
        ("ui", "Cibelle's eyes widen in horror as {0} grabs her hand and forces it onto his throbbing member!", "HandjobSkill.Cast"),
        ("ui", "{0} moans, watching Cibelle's delicate hands slide up and down his length!", "HandjobSkill.Cast"),
        ("ui", "{0}'s hips buck wildly as he paints Cibelle's large breasts white with his cum!", "PaizuriSkill.Cast"),
        ("menu", "Select target for {0}.\n{1} Cancel", "BattleMenus.TargetSelection"),
        ("description", "<color=#6A9DFF>SP Cost: {0}</color>", "ButtonStoreSpell.OnPointerEnter"),
        ("description", "<color=#EAC47F>Cooldown: {0}</color>", "ButtonStoreSpell.OnPointerEnter"),
        ("description", "Required Oral Heat: {0}", "HSkill.UpdateDescription"),
        ("description", "Required Vaginal Heat: {0}", "HSkill.UpdateDescription"),
        ("description", "Required Anal Heat: {0}", "HSkill.UpdateDescription"),
        ("description", "<color={0}>Required Oral Heat: {1}</color>", "HSkill.UpdateDescription"),
        ("description", "<color={0}>Required Vaginal Heat: {1}</color>", "HSkill.UpdateDescription"),
        ("description", "<color={0}>Required Anal Heat: {1}</color>", "HSkill.UpdateDescription"),
        ("description", "<color=#9C9C9C>Try to struggle out of a hold.\nSuccess chance: <color=#FFD839>{0}%</color></color>", "StruggleSkill.HeatRequirementMet"),
        ("description", "{0}\n<color=#9C9C9C><size=26>({1} / {2})</size></color>", "ButtonStoreTech.Assign"),
        ("ui", "Cibelle casts {0}!", "Spell.Cast"),
        ("ui", "Cibelle uses her <color=#A6C8FF>{0}</color>!", "Tech.Cast"),
        ("description", "An unrefined fire spell. Explodes after a set time, dealing damage.\nDamage: {0} - {1}.", "MinorFireball.ctor"),
        ("description", "Evokes a burning holy Light, dealing <color=#9dd67e>{0} - {1}</color> damage, with a chance of inflicting Blind.", "SpellLight.Scale"),
        ("description", "Cibelle concentrates inwardly, restoring <color=#A6C8FF>{0}</color> SP.", "SpellConcentrate.Scale"),
        ("description", "A flash of disorienting light <color=#FFD839>Stuns</color> Cibelle's target for <color=#FFD839>{0}</color> turns.", "BedazzleTech.Scale"),
        ("description", "Cibelle attempts to conflagrate her target, dealing <color=#E45656>{0} - {1}</color> damage.", "BlessedFireTech.Scale"),
        ("description", "Cibelle attempts to arrest all heat in her target, dealing <color=#E45656>{0} - {1}</color> damage and slowing the target by <color=#9dd67e>{2}%</color> for <color=#FFD839>{3}</color> turns.", "BlessedIceTech.Scale"),
        ("description", "Cibelle lays her hands upon her target, magically restoring <color=#67FF56>{0}</color> hit points.", "CureMinorWoundsTech.Scale"),
        ("description", "Cibelle's constancy of faith allows her to dispel <color=#FFD839>all debuffs</color> on herself, or dispel <color=#FFD839>most buffs</color> on an enemy.", "CureTech.Scale"),
        ("description", "Cibelle chases away lascivious thoughs, lowering her Heat Gauges by <color=#FFD839>{0}%</color>.", "EndureDesireTech.Scale"),
        ("description", "A simple offensive technique.\nCauses a small explosion to occur on a target surface, dealing <color=#E45656>{0} - {1}</color> damage, and <color=#E45656>burning</color> for <color=#FFD839>{2}</color> turns.", "FaerieFireTech.Scale"),
        ("description", "Cibelle aims a miniature explosion at her target, dealing <color=#E45656>{0} - {1}</color> damage.", "FirecrackerTech.Scale"),
        ("description", "Cibelle hurls a bolt of flame at her target, dealing <color=#E45656>{0} - {1}</color> points of damage.", "FlameBoltTech.Scale"),
        ("description", "A holy shield envelops Cibelle, nullifying the next <color=#A6C8FF>{0}</color> points of incoming damage.\nLasts for {1} turns.", "FortifyTech.Scale"),
        ("description", "Divine wrath is called down upon Cibelle's enemy, dealing <color=#E45656>{0}</color> damage each turn for <color=#FFD839>{1}</color> turns.", "GodrayTech.Scale"),
        ("description", "Mends the wounds of targeted creature, restoring <color=#67FF56>{0}</color> Hit Points.", "HealingTech.Scale"),
        ("description", "Increases attack by <color=#E45656>{0}%</color>.", "InnerHeartTech.Scale"),
        ("description", "Cibelle converts her very life force into magical energy, dealing <color=#E45656>{0}</color> damage to herself and restoring <color=#A6C8FF>{1}</color> SP.", "LifeTapTech.Scale"),
        ("description", "Cibelle attempts to restore her garments, restoring <color=#FFD839>{0}%</color> of their maximum durability.", "MendTech.Scale"),
        ("description", "Cibelle causes her target to become suddenly exhausted, slowing its <color=#9dd67e>Speed by 20%</color>.\nLasts for {0} turns.", "MinorFootsoreTech.ctor"),
        ("description", "Cibelle infuses her target's limbs with magic, increasing their <color=#9dd67e>Speed</color> by <color=#9dd67e>{0}%</color>.\nLasts for {1} turns.", "MinorHasteTech.Scale"),
        ("description", "Cibelle lays her hands upon her target, magically restoring <color=#67FF56>{0}</color> hit points per turn for <color=#FFD839>{1}</color> turns.", "RestorationTech.Scale"),
        ("description", "A magical shield envelops Cibelle, nullifying the next <color=#A6C8FF>{0}</color> points of incoming damage.\nLasts for {1} turns.", "ShieldTech.Scale"),
        ("description", "Cibelle infuses her target's limbs with magic, increasing their <color=#9dd67e>Speed</color> by <color=#9dd67e>{0}%</color>.\nLasts for {1} turns.", "SilkBootsTech.ctor"),
        ("description", "A surge of magical power pushes Cibelle's target to their limit, increasing their <color=#A6C8FF>Spell Amplification</color> by <color=#67FF56>{0}%</color> and their <color=#A6C8FF>Attack Damage</color> by <color=#67FF56>{1}%</color>, while draining <color=#E45656>{2}%</color> of their <color=#67FF56>maximum HP</color> per turn.\nLasts for {3} turns.", "SpellsurgeTech.Scale"),
        ("description", "Cibelle takes a deep breath, lowering her <color=#fb82ff>{0}</color> by <color=#FFD839>{1}</color>.", "SuppressDesireTech.Scale"),
        ("description", "<color=#67FF56>Next Level:</color><color=#E45656>\nDamage: </color>{0} - {1}", "BlessedFireTech.NextLevelPreview"),
        ("description", "<color=#67FF56>Next Level:</color><color=#E45656>\nDamage: </color>{0} - {1}<color=#9dd67e>\nSlow: </color>{2}%", "BlessedIceTech.NextLevelPreview"),
        ("description", "<color=#67FF56>Next Level:</color><color=#FFD839>\nHeat Gauge reduction: </color>{0}%", "EndureDesireTech.NextLevelPreview"),
        ("description", "<color=#67FF56>Next Level:</color><color=#E45656>\nDamage : </color>{0} - {1}", "FirecrackerTech.NextLevelPreview"),
        ("description", "<color=#67FF56>Next Level:</color><color=#E45656>\nDamage: </color>{0} - {1}", "FlameBoltTech.NextLevelPreview"),
        ("description", "<color=#67FF56>Next Level:</color><color=#A6C8FF>\nDamage Blocked: </color>{0}", "FortifyTech.NextLevelPreview"),
        ("description", "<color=#67FF56>Next Level:</color>\nRestores <color=#FFD839>{0}%</color> of maximum durability.", "MendTech.NextLevelPreview"),
        ("description", "<color=#67FF56>Next Level:</color><color=#9dd67e>\nSpeed increase: </color>{0}%", "MinorHasteTech.NextLevelPreview"),
        ("description", "<color=#67FF56>Next Level:</color>\nHP Restoration per turn : <color=#67FF56>{0}</color>", "RestorationTech.NextLevelPreview"),
        ("description", "{0}\n\n<color=#67FF56>Next Level:</color>\n{1}", "TreeSkill.UpdateDescription.LevelZero"),
        ("description", "{0}\n\n<color=#FFD839>Current Level: {1}</color>\n{2}\n\n<color=#67FF56>Next Level:</color>\n{3}", "TreeSkill.UpdateDescription.MiddleLevel"),
        ("description", "{0}\n\n<color=#FFD839>Current Level: {1}</color>\n{2}", "TreeSkill.UpdateDescription.MaxLevel"),
        ("ui", "{0}\n<color={1}><size=26>({2} / {3})</size></color>", "HSkillTreeButton.Assign"),
        ("description", "<color=#E45656>Attack Damage increase: </color>+{0}%\n<color=#9dd67e>Speed increase: </color>+{1}%", "TSKConsolidatedFire.UpdateDescription"),
        ("description", "Pleasure Damage received: -{0}%\nHeat build up: -{1}%", "TSKConstancy.UpdateDescription"),
        ("description", "<color=#A6C8FF>Essence gained: </color>+{0}%", "TSKEssenceDrainer.UpdateDescription"),
        ("description", "<color=#9dd67e>Evasion: </color>+{0}%", "TSKFleetFooted.UpdateDescription"),
        ("description", "<color=#A6C8FF>Spell Amplification: </color>+{0}%", "TSKInnerFire.UpdateDescription"),
        ("description", "<color=#fb82ff>Pleasure Damage: </color>{0}", "TSKMasochism.UpdateDescription"),
        ("description", "<color=#A6C8FF>Pleasure Res. per orgasm: </color>+{0}%", "TSKNeverTappedOut.UpdateDescription"),
        ("description", "<color=#A6C8FF>Damage Reduction: </color>+{0}%", "TSKOrgasmicResistance.UpdateDescription"),
        ("description", "<color=#fb82ff>Pleasure Damage: </color>+{0}%", "TSKPleasureAffinity.UpdateDescription"),
        ("description", "<color=#fb82ff>Pleasure Resistance: </color>+{0}%", "TSKPleasureResistant.UpdateDescription.Current"),
        ("description", "<color=#A6C8FF>Pleasure Resistance: </color>+{0}%", "TSKPleasureResistant.UpdateDescription.Next"),
        ("description", "<color=#E45656>Critical Hit rate: </color>+{0}%", "TSKSurgicalBurn.UpdateDescription"),
        ("description", "<color=#67FF56>HP Regeneration: </color> +{0}", "TSKVirtue.UpdateDescription"),
        ("description", "Consolidated Fire\n[ <color=#A6C8FF>Passive </color>] Increases Cibelle's <color=#E45656>Attack Damage</color>, as well as her <color=#9dd67e>Speed</color>.", "TSKConsolidatedFire.UpdateDescription"),
        ("description", "[ <color=#A6C8FF>Passive</color> ] Reduces <color=#fb82ff>Pleasure Damage</color> taken as well as <color=#fb82ff>Heat</color> build up.", "TSKConstancy.UpdateDescription"),
        ("description", "Essence Drainer\n[ <color=#A6C8FF>Passive </color>] Increases the <color=#A6C8FF>Essence</color> gained by draining enemies sexually.", "TSKEssenceDrainer.UpdateDescription"),
        ("description", "[ <color=#A6C8FF>Passive </color>] Increases Cibelle's <color=#9dd67e>Evasion</color>.", "TSKFleetFooted.UpdateDescription"),
        ("description", "[ <color=#A6C8FF>Passive </color>] Increases Cibelle's <color=#A6C8FF>Spell Amplification</color>.", "TSKInnerFire.UpdateDescription"),
        ("description", "[ <color=#A6C8FF>Passive </color>] Whenever Cibelle gets hit, she retaliates by dealing <color=#fb82ff>Pleasure Damage</color>.", "TSKMasochism.UpdateDescription"),
        ("description", "Never Tapped Out\n[ <color=#A6C8FF>Passive </color>] Each successive orgasm increases Cibelle's <color=#A6C8FF>Pleasure Resistance</color>.\nThis bonus resets upon resting.", "TSKNeverTappedOut.UpdateDescription"),
        ("description", "[ <color=#A6C8FF>Passive </color>] Reduces <color=#A6C8FF>Damage taken with each Orgasm</color>.", "TSKOrgasmicResistance.UpdateDescription"),
        ("description", "[ <color=#A6C8FF>Passive </color>] Increases the <color=#fb82ff>Pleasure Damage</color> that Cibelle deals.", "TSKPleasureAffinity.UpdateDescription"),
        ("description", "[ <color=#A6C8FF>Passive </color>] Increases Cibelle's <color=#A6C8FF>Pleasure Resistance</color>.", "TSKPleasureResistant.UpdateDescription"),
        ("description", "Surgical Burn\n[ <color=#A6C8FF>Passive </color>] Increases Cibelle's <color=#E45656>Critical Hit</color> rate.", "TSKSurgicalBurn.UpdateDescription"),
        ("description", "[ <color=#A6C8FF>Passive</color> ] Increases Cibelle's hit point regeneration.", "TSKVirtue.UpdateDescription"),
        ("description", "Aggressive Suction\n[Passive] Raises damage dealt using <color=#A6C8FF>oral</color> skills.", "AggressiveSuction_TreeSkill.ctor"),
        ("description", "Sucked Silly\n[Passive] Increases <color=#A6C8FF>essence</color> recieved after using <color=#A6C8FF>oral</color> skills.", "SuckedSilly_TreeSkill.ctor"),
        ("description", "Endurance\n[ <color=#A6C8FF>Passive </color>] Once per battle, after fainting, Cibelle will resurrect and heal for half of her maximum Hit Points.", "TSKEndurance.ctor"),
        ("description", "Glyph of Purity\n[ <color=#A6C8FF>Passive</color> ] Protects Cibelle from being sexually penetrated <color=#A6C8FF>once</color> per battle.", "TSKGlyphOfPurity.ctor"),
        ("description", "[ <color=#A6C8FF>Passive </color>] Allows Cibelle's spells to <color=#E45656>Critically Hit</color>, with chance based on her <color=#9dd67e>AGI</color>.", "TSKLuckySpark.ctor"),
        ("description", "Acquires the <color=#A6C8FF>Mend</color> skill.\n<color=#A6C8FF>Passive: </color> Increases the durability of Cibelle's clothes by <color=#FFD839>50%</color> for <color=#FFD839>3</color> turns.", "TSKMending.ctor"),
        ("description", "Kiss\nAcquires the <color=#fb82ff>Kiss</color> skill.", "Kiss_TreeSkill.ctor"),
        ("description", "Blessed Fire\nAcquires the <color=#E45656>Blessed Fire</color> skill.", "TSKBlessedFire.ctor"),
        ("description", "Blessed Ice\nAcquires the <color=#A6C8FF>Blessed Ice</color> skill.", "TSKBlessedIce.ctor"),
        ("description", "Cure\nAcquires the <color=#67FF56>Cure</color> skill.", "TSKCure.ctor"),
        ("description", "Endure Desire\nAcquires the <color=#A6C8FF>Endure Desire</color> skill.", "TSKEndureDesire.ctor"),
        ("description", "Firecracker\nAcquires the <color=#E45656>Firecracker</color> skill.", "TSKFirecracker.ctor"),
        ("description", "Flame Bolt\nAcquires the <color=#E45656>Flame Bolt</color> skill.", "TSKFlameBolt.ctor"),
        ("description", "Fortify\nAcquires the <color=#A6C8FF>Fortify</color> skill.", "TSKFortify.ctor"),
        ("description", "Godray\nAcquires the <color=#FFD839>Godray</color> skill.", "TSKGodray.ctor"),
        ("description", "Minor Haste\nAcquires the <color=#FFD839>Minor Haste</color> skill.", "TSKMinorHaste.ctor"),
        ("description", "Restoration\nAcquires the <color=#67FF56>Restoration</color> skill.", "TSKRestoration.ctor"),
    ];

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly object _diagnosticGate = new();
    private readonly HashSet<string> _reportedDiagnostics = new(StringComparer.Ordinal);
    private readonly Action<CatalogScanDiagnostic>? _diagnosticSink;
    private readonly string? _sourceLanguage;
    internal bool AutoLanguageResolved { get; init; }
    private readonly RenPySourceLanguageLayer? _sourceLayer;
    private readonly string? _runtimeData;
    private readonly RenPyNameSources? _nameSources;
    private long _skippedItemCount;

    public GameTextCatalogScanner(Action<CatalogScanDiagnostic>? diagnosticSink = null,
        string? sourceLanguage = null, RenPySourceLanguageLayer? sourceLayer = null, string? runtimeData = null,
        RenPyNameSources? nameSources = null)
    {
        _nameSources = nameSources;
        _runtimeData = runtimeData;
        _diagnosticSink = diagnosticSink;
        _sourceLanguage = sourceLanguage ?? sourceLayer?.SourceLanguage;
        _sourceLayer = sourceLayer;
    }

    // Reports stay available locally for troubleshooting. No diagnostic
    // strings are included in the catalog entries handed to the translator.
    internal sealed record EngineDiagnostic(string Text, string Source, string Node);
    internal Action<EngineDiagnostic>? OnEngineDiagnostic { get; init; }

    public long SkippedItemCount => Interlocked.Read(ref _skippedItemCount);
    private static readonly JsonSerializerOptions CatalogJsonOptions = new()
    {
        DefaultBufferSize = CatalogCachePlan.Current.L2BlockBytes,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    private static readonly HashSet<string> OrdinaryTextExtensions = new(
        [".txt", ".json", ".xml", ".csv", ".yaml", ".yml"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> IgnoredOrdinaryFileNames = new(
        ["error.txt", "errors.txt", "log.txt", "stderr.txt", "stdout.txt", "traceback.txt"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> IgnoredDirectoryNames = new(
        [
            ".git", ".svn", "bin", "obj", "cache", "caches", "crash", "crashes",
            "log", "logs", "save", "saves", "savedata", "mono", "monobleedingedge",
            "lib", "renpy", "live-translator-data", "livetranslatordata",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> TechnicalFileExtensions = new(
        [
            ".anim", ".asset", ".assets", ".avi", ".bundle", ".bytes", ".controller",
            ".cs", ".dll", ".exe", ".fbx", ".gif", ".jpeg", ".jpg", ".json",
            ".mat", ".meta", ".mp3", ".mp4", ".ogg", ".otf", ".png", ".prefab",
            ".shader", ".ttf", ".wav", ".webm", ".xml",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> RenPyVisibleLiteralFields = new(
        [
            "body", "caption", "comment", "content", "desc", "description", "detail",
            "display_name", "label_text", "message", "name", "placeholder", "prompt",
            "quote", "sender_name", "subject", "subtitle", "text", "thread_name", "title",
            "tooltip",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> RenPyControlLiteralFields = new(
        [
            "action", "app", "audio", "author", "author_id", "callback", "channel",
            "condition", "creator", "creator_id", "file", "font", "handle", "icon", "id",
            "image", "key", "label", "mode", "node", "path", "pid", "screen", "sound",
            "style", "thread_id", "tid", "type", "user_id", "username", "value", "variable",
            "who",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> RpgNameDatabaseFiles = new(
        ["Actors", "Armors", "Classes", "Enemies", "Items", "Quests", "Skills", "States", "Weapons"],
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> RpgVisibleArrayProperties = new(
        [
            "armorTypes", "elements", "equipTypes", "skillTypes", "terms",
            "weaponTypes",
        ],
        StringComparer.OrdinalIgnoreCase);

    private static readonly Regex GuidRegex = new(
        @"^(?:[0-9a-f]{32}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex QualifiedIdentifierRegex = new(
        @"^[A-Za-z_][A-Za-z0-9_`]*(?:\.[A-Za-z_][A-Za-z0-9_`]*)+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex BareIdentifierRegex = new(
        @"^[A-Za-z_][A-Za-z0-9_]*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RenPyCodeLineRegex = new(
        @"(?m)^\s*(?:@[A-Za-z_][A-Za-z0-9_.]*|(?:async\s+)?def\s+[A-Za-z_]\w*\s*\(|class\s+[A-Za-z_]\w*|(?:if|elif|else|for|while|with|try|except|finally)\b.*:|(?:from|import|return|raise|yield|assert|del|global|nonlocal)\b|[A-Za-z_][A-Za-z0-9_.]*\s*(?:=|\+=|-=|\*=|/=))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RenPyExpressionRegex = new(
        @"^[A-Za-z_][A-Za-z0-9_.]*(?:\s+(?:and|or|is|in|not)\s+|\s*(?:==|!=|<=|>=|<|>)\s*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RenPySentenceEndingRegex = new(
        @"\p{L}[.!?…。！？]+\)?\s*\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RenPyTimedCommand = new(
        @"\A(?:pause[ \t]+[0-9]+(?:\.[0-9]+)?|Dissolve[ \t]*\([ \t]*[0-9]+(?:\.[0-9]+)?[ \t]*\))\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex RenPyPlaybackClip = new(
        @"\A<from[ \t]+[0-9]+(?:\.[0-9]+)?(?:[ \t]+to[ \t]+[0-9]+(?:\.[0-9]+)?)?[ \t]*>audio/[^<>\r\n]+\.(?:mp3|ogg|wav|opus|flac)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ContractionSuffix = new(
        @"\A(?:s|t|m|ll|re|ve|d)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex RenPyCompositeAssignmentRegex = new(
        @"(?m)^\s*(?:[A-Za-z_]\w*(?:\[[^\]\r\n]*\])+|[A-Za-z_]\w*(?:\s*,\s*[A-Za-z_]\w*)+)\s*=",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex RenPyVisibleCollectionAssignmentRegex = new(
        @"(?im)^\s*[A-Za-z_][A-Za-z0-9_]*(?:REPL(?:Y|IES)|COMMENTS?|MESSAGES?|POSTS?|ARTICLES?|FORUMS?|CAPTIONS?|DIALOGUES?|BODY(?:_LINES)?|CONTENTS?|VIDEOS?|FALLBACK)[A-Za-z0-9_]*\s*=",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex Base64BlobRegex = new(
        @"^[A-Za-z0-9+/]{80,}={0,2}$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex UnityBundleLevelRegex = new(
        @"^level\d+(?:\.split\d+)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex UnityInternalUiIdentifierRegex = new(
        @"^(?:Button|Param)[A-Z0-9_]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex DiagnosticPrefixRegex = new(
        @"^[:; ]*(?:INFO|DEBUG|ERROR|WARN)(?:\s*(?:/\s*ERROR)?\s*--|\s*:)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex RpgMapFileRegex = new(
        @"^Map\d+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly IReadOnlyDictionary<ushort, OperandType> IlOperandTypes =
        typeof(OpCodes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.FieldType == typeof(OpCode))
            .Select(field => (OpCode)field.GetValue(null)!)
            .GroupBy(opCode => unchecked((ushort)opCode.Value))
            .ToDictionary(group => group.Key, group => group.First().OperandType);

    public Task<IReadOnlyList<CatalogEntry>> ScanAsync(
        GameInfo game,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(game);
        return Task.Run(
            () => ScanCore(
                Path.GetFullPath(game.RootDirectory),
                Path.GetFullPath(game.DataDirectory),
                game.Engine,
                cancellationToken),
            cancellationToken);
    }

    internal IReadOnlyList<CatalogEntry> ScanDirectory(
        string gameRoot,
        GameEngineKind engine,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameRoot))
        {
            throw new ArgumentException("Game root is required.", nameof(gameRoot));
        }

        var root = Path.GetFullPath(gameRoot);
        if (!Directory.Exists(root))
        {
            throw new DirectoryNotFoundException(root);
        }

        return ScanCore(root, ResolveDataDirectory(root, engine), engine, cancellationToken);
    }

    public async Task SaveCatalogAsync(
        string path,
        IReadOnlyList<CatalogEntry> entries,
        CancellationToken cancellationToken = default,
        IReadOnlyCollection<EngineDiagnostic>? engineDiagnostics = null)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)
            ?? throw new InvalidOperationException("Catalog path has no parent directory.");
        Directory.CreateDirectory(directory);

        var document = new CatalogDocument
        {
            Entries = NormalizeEntries(entries, cancellationToken).ToList(),
            EngineDiagnostics = engineDiagnostics is { Count: > 0 } ? engineDiagnostics : null,
        };
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             64 * 1024,
                             FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await JsonSerializer.SerializeAsync(
                    stream,
                    document,
                    CatalogJsonOptions,
                    cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, fullPath, overwrite: true);
            temporaryPath = string.Empty;
        }
        finally
        {
            if (temporaryPath.Length > 0)
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
    }

    public async Task<IReadOnlyList<CatalogEntry>> LoadCatalogAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(path);
        await using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var document = await JsonSerializer.DeserializeAsync<CatalogDocument>(
            stream,
            CatalogJsonOptions,
            cancellationToken)
            ?? throw new InvalidDataException("Catalog JSON is empty.");
        if (document.SchemaVersion != CatalogSchemaVersion)
        {
            throw new InvalidDataException($"Unsupported catalog schema {document.SchemaVersion}.");
        }

        // Older catalogs split a lint report into independent rows. Match
        // its first line before filtering, regardless of catalog sort order.
        var reports = document.Entries
            .Where(row => row?.Node == "line:1" && row.Context?.StartsWith("file:", StringComparison.Ordinal) == true
                && row.Text != null && DiagnosticTextPolicy.IsRenPyLintHeader(row.Text))
            .Select(row => row.Source).ToHashSet(StringComparer.Ordinal);
        if (reports.Count != 0)
            document.Entries.RemoveAll(row => row != null && reports.Contains(row.Source)
                && row.Context?.StartsWith("file:", StringComparison.Ordinal) == true);
        RemoveDistributionNotices(document.Entries);
        RemoveDevelopmentExports(document.Entries, cancellationToken);
        RenPyCompiledMetadata.PlaybackBindings.RemoveFromLegacyCatalog(document.Entries);
        return NormalizeEntries(document.Entries, cancellationToken);
    }

    private IReadOnlyList<CatalogEntry> ScanCore(
        string root,
        string dataDirectory,
        GameEngineKind engine,
        CancellationToken cancellationToken)
    {
        var entries = new List<CatalogEntry>();
        ScanRuntimeMisses(root, entries, cancellationToken, engine);

        switch (engine)
        {
            case GameEngineKind.UnityMono:
                ScanUnityMono(root, dataDirectory, entries, cancellationToken);
                break;
            case GameEngineKind.RpgMakerMv:
            case GameEngineKind.RpgMakerMz:
                ScanRpgMaker(root, dataDirectory, entries, cancellationToken);
                break;
            case GameEngineKind.RenPy:
                ScanRenPy(root, dataDirectory, entries, cancellationToken);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(engine), engine, null);
        }

        ScanOrdinaryTextFiles(root, dataDirectory, engine, entries, cancellationToken);
        RemoveDistributionNotices(entries);
        RemoveDevelopmentExports(entries, cancellationToken);
        if (engine == GameEngineKind.RenPy && !string.IsNullOrWhiteSpace(_sourceLanguage))
            entries.RemoveAll(entry => !RenPySourceLanguageLayer.IsCompatibleSourceText(entry.Text, _sourceLanguage));
        return NormalizeEntries(entries, cancellationToken);
    }

    private static string ResolveDataDirectory(string root, GameEngineKind engine)
    {
        if (engine == GameEngineKind.RenPy)
        {
            var game = Path.Combine(root, "game");
            return Directory.Exists(game) ? game : root;
        }

        if (engine is GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz)
        {
            var webRoot = Directory.Exists(Path.Combine(root, "www", "data"))
                ? Path.Combine(root, "www")
                : root;
            var data = Path.Combine(webRoot, "data");
            return Directory.Exists(data) ? data : webRoot;
        }

        if (root.EndsWith("_Data", StringComparison.OrdinalIgnoreCase))
        {
            return root;
        }

        return Directory
                   .EnumerateDirectories(root, "*_Data", SearchOption.TopDirectoryOnly)
                   .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                   .FirstOrDefault(path => Directory.Exists(Path.Combine(path, "Managed"))
                                           && Directory.EnumerateFiles(
                                               Path.Combine(path, "Managed"),
                                               "*.dll",
                                               SearchOption.TopDirectoryOnly).Any())
               ?? root;
    }

    private void ScanRuntimeMisses(
        string root,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken,
        GameEngineKind engine)
    {
        foreach (var entry in ReadRuntimeMisses(root, cancellationToken, _runtimeData, engine))
        {
            entries.Add(entry);
            var template = RuntimeTextSource.Normalize(entry.Kind, entry.Text);
            if (!string.Equals(template, entry.Text, StringComparison.Ordinal))
            {
                entries.Add(entry with
                {
                    Text = template,
                    Node = "runtime-template:" + entry.Node,
                });
            }
        }
    }

    internal static IReadOnlyList<CatalogEntry> ReadRuntimeMisses(
        string root,
        CancellationToken cancellationToken = default, string? runtimeData = null,
        GameEngineKind? engine = null)
    {
        var entries = new List<CatalogEntry>();
        var path = Path.Combine(runtimeData ?? Path.Combine(root, "LiveTranslatorData"), "runtime-misses.tsv");
        if (!File.Exists(path))
        {
            return entries;
        }

        var source = "LiveTranslatorData/runtime-misses.tsv";
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var lineNumber = 0;
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                64 * 1024,
                FileOptions.SequentialScan);
            using var reader = new StreamReader(
                stream,
                StrictUtf8,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 64 * 1024,
                leaveOpen: false);
            while (reader.ReadLine() is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                lineNumber++;
                if (line.Length == 0 || line.Length > MaximumRuntimeMissEncodedChars)
                {
                    continue;
                }

                var parts = line.Split('\t', 3);
                if (parts.Length < 2)
                {
                    continue;
                }

                var kind = SanitizeKind(parts[0]);
                byte[] bytes;
                try
                {
                    bytes = Convert.FromBase64String(parts[1]);
                }
                catch (FormatException)
                {
                    continue;
                }

                string text;
                try
                {
                    text = NormalizeText(StrictUtf8.GetString(bytes));
                }
                catch (DecoderFallbackException)
                {
                    continue;
                }

                if (!IsStructurallyValidText(text) || DiagnosticTextPolicy.IsDiagnosticText(text))
                {
                    continue;
                }

                var reportedSource = parts.Length == 3
                    ? NormalizeRuntimeIdentity(parts[2])
                    : string.Empty;
                if (engine is GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz)
                {
                    if (!BridgeServer.IsTextKind(kind)) continue;
                    kind = CatalogSpeaker.NormalizeRpgMakerHistory(kind, reportedSource);
                }
                // Older misses may lack a source. Only a known Ren'Py project
                // can discard those before numeric UI templates are generated.
                if (RenPyCompiledMetadata.IsColorLiteral(kind, text)
                    && (engine == GameEngineKind.RenPy
                        || engine == null && RenPyCompiledMetadata.IsRenPyHistory(reportedSource))) continue;
                var identity = string.Join('\u001e', kind, text, reportedSource);
                if (!seen.Add(identity))
                {
                    continue;
                }

                entries.Add(new CatalogEntry(
                    kind,
                    text,
                    reportedSource,
                    source,
                    $"line:{lineNumber}"));
            }
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or DecoderFallbackException)
        {
            // A partially written telemetry file must not block the next launch.
        }

        return entries;
    }

    internal void ScanUnityAssetsOnly(string root,string dataDirectory,ICollection<CatalogEntry> entries,CancellationToken token)
    {
        ScanUnityBundles(root,dataDirectory,entries,token);
        ScanStandaloneUnityAssets(root,dataDirectory,entries,token);
    }

    internal IReadOnlyList<CatalogEntry> UnityProject(GameInfo game,CancellationToken token)
    {
        if(game.Engine!=GameEngineKind.UnityMono)throw new InvalidDataException("Unity Mono x64 required.");
        var entries=new List<CatalogEntry>();
        ScanUnityMono(game.RootDirectory,game.DataDirectory,entries,token);
        return NormalizeEntries(entries, token);
    }

    private void ScanUnityMono(
        string root,
        string dataDirectory,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        var managedDirectory = Path.Combine(dataDirectory, "Managed");
        if (Directory.Exists(managedDirectory))
        {
            foreach (var assemblyPath in Directory
                         .EnumerateFiles(managedDirectory, "*.dll", SearchOption.TopDirectoryOnly)
                         .Where(path => IsGameManagedAssemblyName(Path.GetFileName(path)))
                         .OrderBy(path => path.StartsWith(
                             Path.Combine(managedDirectory, "Assembly-CSharp"),
                             StringComparison.OrdinalIgnoreCase)
                             ? 0
                             : 1)
                         .ThenBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                ScanManagedAssembly(root, assemblyPath, entries, cancellationToken);
            }
        }

        ScanUnityAssetsOnly(root,dataDirectory,entries,cancellationToken);
    }

    private static bool IsGameManagedAssemblyName(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        if (name.StartsWith("Assembly-CSharp", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string[] excludedPrefixes =
        [
            "Boo.", "Castle.", "ICSharpCode.", "I18N", "JetBrains.", "Microsoft.",
            "Mono.", "Newtonsoft.", "nunit.", "System", "Unity.", "UnityEngine.",
            "YamlDotNet",
        ];
        return name is not ("mscorlib" or "netstandard" or "protobuf-net")
               && !excludedPrefixes.Any(prefix => name.StartsWith(
                   prefix,
                   StringComparison.OrdinalIgnoreCase));
    }

    private static void ScanManagedAssembly(
        string root,
        string assemblyPath,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        try
        {
            var isCibelleAssembly = IsCibelleAssembly(assemblyPath);
            using var stream = new FileStream(
                assemblyPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                128 * 1024,
                FileOptions.RandomAccess);
            using var peReader = new PEReader(stream, PEStreamOptions.LeaveOpen);
            if (!peReader.HasMetadata)
            {
                return;
            }

            var metadata = peReader.GetMetadataReader();
            var source = RelativeSource(root, assemblyPath);
            foreach (var typeHandle in metadata.TypeDefinitions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var type = metadata.GetTypeDefinition(typeHandle);
                var typeName = GetTypeName(metadata, typeHandle);
                foreach (var methodHandle in type.GetMethods())
                {
                    var method = metadata.GetMethodDefinition(methodHandle);
                    if (method.RelativeVirtualAddress == 0)
                    {
                        continue;
                    }

                    var methodName = metadata.GetString(method.Name);
                    var context = $"{typeName}.{methodName}";
                    MethodBodyBlock body;
                    try
                    {
                        body = peReader.GetMethodBody(method.RelativeVirtualAddress);
                    }
                    catch (BadImageFormatException)
                    {
                        continue;
                    }

                    var il = body.GetILBytes();
                    if (il is null)
                    {
                        continue;
                    }

                    foreach (var (offset, token) in ReadLdstrInstructions(il))
                    {
                        string rawText;
                        string text;
                        try
                        {
                            rawText = metadata.GetUserString(
                                MetadataTokens.UserStringHandle(token & 0x00FFFFFF));
                            text = NormalizeText(rawText);
                        }
                        catch (Exception exception) when (exception is BadImageFormatException
                                                          or ArgumentOutOfRangeException)
                        {
                            continue;
                        }

                        if (isCibelleAssembly
                            && TryCreateCibelleLeadingCaptureTemplate(
                                context,
                                rawText,
                                out var dynamicTemplate)
                            && IsPlayerVisibleCandidate(dynamicTemplate))
                        {
                            entries.Add(new CatalogEntry(
                                "ui",
                                dynamicTemplate,
                                context,
                                source,
                                $"{context}@IL_{offset:X4}:leading-capture"));
                        }

                        if (!IsPlayerVisibleCandidate(text))
                        {
                            continue;
                        }

                        entries.Add(new CatalogEntry(
                            InferKind(context, text, "script"),
                            text,
                            context,
                            source,
                            $"{context}@IL_{offset:X4}"));
                    }
                }
            }

            if (isCibelleAssembly)
            {
                AddCibelleDynamicTemplates(entries, source);
            }
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or BadImageFormatException)
        {
            // A broken optional assembly should not erase other catalog sources.
        }
    }

    private static bool IsCibelleAssembly(string assemblyPath)
    {
        if (!string.Equals(
                Path.GetFileName(assemblyPath),
                "Assembly-CSharp.dll",
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(
                assemblyPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                128 * 1024,
                FileOptions.SequentialScan);
            return string.Equals(
                Convert.ToHexString(SHA256.HashData(stream)),
                CibelleAssemblySha256,
                StringComparison.Ordinal);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void AddCibelleDynamicTemplates(
        ICollection<CatalogEntry> entries,
        string source)
    {
        for (var index = 0; index < CibelleDynamicTemplates.Length; index++)
        {
            var template = CibelleDynamicTemplates[index];
            entries.Add(new CatalogEntry(
                template.Kind,
                template.Text,
                template.Context,
                source,
                $"dynamic-template:{index + 1}:{template.Context}"));
        }
    }

    internal static bool TryCreateCibelleLeadingCaptureTemplate(
        string context,
        string rawText,
        out string template)
    {
        template = string.Empty;
        if (string.IsNullOrEmpty(context)
            || string.IsNullOrEmpty(rawText)
            || !context.StartsWith("AddHText.<", StringComparison.Ordinal)
            || context.IndexOf("g__narrative|", StringComparison.Ordinal) < 0)
        {
            return false;
        }

        var literal = rawText.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .TrimEnd();
        if (literal.Length < 20
            || !literal.Any(char.IsLetter)
            || (literal[0] != ' '
                && !literal.StartsWith("'s ", StringComparison.Ordinal)))
        {
            return false;
        }

        template = "{0}" + literal;
        return true;
    }

    private static IEnumerable<(int Offset, int Token)> ReadLdstrInstructions(
        IReadOnlyList<byte> il)
    {
        var offset = 0;
        while (offset < il.Count)
        {
            var instructionOffset = offset;
            var first = il[offset++];
            ushort value;
            if (first == 0xFE)
            {
                if (offset >= il.Count)
                {
                    yield break;
                }

                value = (ushort)(0xFE00 | il[offset++]);
            }
            else
            {
                value = first;
            }

            if (!IlOperandTypes.TryGetValue(value, out var operandType))
            {
                yield break;
            }

            var operandOffset = offset;
            var operandSize = GetIlOperandSize(operandType, il, operandOffset);
            if (operandSize < 0 || operandOffset > il.Count - operandSize)
            {
                yield break;
            }

            if (value == unchecked((ushort)OpCodes.Ldstr.Value) && operandSize == 4)
            {
                var token = ReadInt32LittleEndian(il, operandOffset);
                if ((token & unchecked((int)0xFF000000)) == 0x70000000)
                {
                    yield return (instructionOffset, token);
                }
            }

            offset += operandSize;
        }
    }

    private static int GetIlOperandSize(
        OperandType operandType,
        IReadOnlyList<byte> il,
        int operandOffset)
    {
        return operandType switch
        {
            OperandType.InlineNone => 0,
            OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
            OperandType.InlineVar => 2,
            OperandType.InlineBrTarget
                or OperandType.InlineField
                or OperandType.InlineI
                or OperandType.InlineMethod
                or OperandType.InlineSig
                or OperandType.InlineString
                or OperandType.InlineTok
                or OperandType.InlineType
                or OperandType.ShortInlineR => 4,
            OperandType.InlineI8 or OperandType.InlineR => 8,
            OperandType.InlineSwitch => ReadSwitchSize(il, operandOffset),
            _ => -1,
        };
    }

    private static int ReadSwitchSize(IReadOnlyList<byte> il, int offset)
    {
        if (offset > il.Count - 4)
        {
            return -1;
        }

        var count = ReadInt32LittleEndian(il, offset);
        return count is < 0 or > 0x100000 || count > (int.MaxValue - 4) / 4
            ? -1
            : 4 + (count * 4);
    }

    private static int ReadInt32LittleEndian(IReadOnlyList<byte> bytes, int offset)
    {
        return bytes[offset]
               | (bytes[offset + 1] << 8)
               | (bytes[offset + 2] << 16)
               | (bytes[offset + 3] << 24);
    }

    private static string GetTypeName(MetadataReader metadata, TypeDefinitionHandle handle)
    {
        var type = metadata.GetTypeDefinition(handle);
        var name = metadata.GetString(type.Name);
        var declaring = type.GetDeclaringType();
        if (!declaring.IsNil)
        {
            return $"{GetTypeName(metadata, declaring)}+{name}";
        }

        var typeNamespace = metadata.GetString(type.Namespace);
        return typeNamespace.Length == 0 ? name : $"{typeNamespace}.{name}";
    }

    private void ScanUnityBundles(
        string root,
        string dataDirectory,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        var manager = new AssetsManager();
        foreach (var bundlePath in EnumerateFiles(dataDirectory, cancellationToken)
                     .Where(IsUnityFsBundle)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            BundleFileInstance? bundle = null;
            try
            {
                bundle = manager.LoadBundleFile(bundlePath, false);
                foreach (var internalName in bundle.file.GetAllFileNames()
                             .Where(IsSerializedUnityFileName)
                             .OrderBy(name => name, StringComparer.OrdinalIgnoreCase))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    AssetsFileInstance? assets = null;
                    try
                    {
                        assets = manager.LoadAssetsFileFromBundle(bundle, internalName, false);
                        if (assets is null)
                        {
                            ReportDiagnostic(RelativeSource(root, bundlePath), "unity_bundle", "not_serialized_assets", internalName);
                            continue;
                        }
                        var normalizedInternalName = internalName.Replace('\\', '/');
                        ScanUnityAssetsInstance(
                            assets,
                            $"{RelativeSource(root, bundlePath)}!{normalizedInternalName}",
                            normalizedInternalName,
                            entries,
                            cancellationToken);
                    }
                    catch (Exception exception) when (exception is IOException
                                                      or InvalidDataException
                                                      or ArgumentException
                                                      or IndexOutOfRangeException
                                                      or NullReferenceException
                                                      or OverflowException)
                    {
                        ReportDiagnostic(RelativeSource(root, bundlePath), "unity_bundle", ClassifyCatalogFailure(exception), internalName);
                    }
                    finally
                    {
                        if (assets is not null)
                        {
                            manager.UnloadAssetsFile(assets);
                        }
                    }
                }
            }
            catch (Exception exception) when (exception is IOException
                                              or InvalidDataException
                                              or ArgumentException
                                              or IndexOutOfRangeException
                                              or NullReferenceException
                                              or OverflowException)
            {
                ReportDiagnostic(RelativeSource(root, bundlePath), "unity_bundle", ClassifyCatalogFailure(exception));
            }
            finally
            {
                if (bundle is not null)
                {
                    manager.UnloadBundleFile(bundle);
                }
            }
        }
    }

    private static void ScanStandaloneUnityAssets(
        string root,
        string dataDirectory,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        var manager = new AssetsManager();
        foreach (var path in EnumerateFiles(dataDirectory, cancellationToken)
                     .Where(path => IsSerializedUnityFileName(Path.GetFileName(path)))
                     .Where(path => !IsUnityFsBundle(path))
                     .Where(IsLikelySerializedAssetsFile)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            AssetsFileInstance? assets = null;
            try
            {
                assets = manager.LoadAssetsFile(path, false);
                ScanUnityAssetsInstance(
                    assets,
                    RelativeSource(root, path),
                    Path.GetFileName(path),
                    entries,
                    cancellationToken);
            }
            catch (Exception exception) when (exception is IOException
                                              or InvalidDataException
                                              or ArgumentException
                                              or IndexOutOfRangeException
                                              or NullReferenceException)
            {
            }
            finally
            {
                if (assets is not null)
                {
                    manager.UnloadAssetsFile(assets);
                }
            }
        }
    }

    private static bool IsLikelySerializedAssetsFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Length < 20)
            {
                return false;
            }

            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                20,
                FileOptions.SequentialScan);
            Span<byte> header = stackalloc byte[16];
            if (stream.Read(header) != header.Length)
            {
                return false;
            }

            var metadataSize = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
            var declaredFileSize = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(4, 4));
            var version = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(8, 4));
            var dataOffset = BinaryPrimitives.ReadUInt32BigEndian(header.Slice(12, 4));
            return metadataSize > 0
                   && version is >= 5 and <= 100
                   && (version >= 22 || declaredFileSize == info.Length)
                   && (version >= 22 || dataOffset < info.Length);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void ScanUnityAssetsInstance(
        AssetsFileInstance assets,
        string source,
        string contextName,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        foreach (var info in assets.file.GetAssetsOfType(AssetClassID.MonoBehaviour))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (info.ByteSize is 0 or > MaximumUnityObjectBytes)
            {
                continue;
            }

            var bytes = ReadUnityObjectBytes(assets, info);
            foreach (var (offset, text) in ExtractAlignedUtf8Strings(bytes))
            {
                if (IsUnityPlaceholder(text))
                {
                    continue;
                }

                entries.Add(new CatalogEntry(
                    InferKind(contextName, text, "unity-serialized"),
                    text,
                    $"MonoBehaviour:{contextName}",
                    source,
                    $"PathID:{info.PathId}/offset:0x{offset:X}"));
            }
        }

        foreach (var info in assets.file.GetAssetsOfType(AssetClassID.TextAsset))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (info.ByteSize is 0 or > MaximumTextFileBytes)
            {
                continue;
            }

            var bytes = ReadUnityObjectBytes(assets, info);
            if (TryExtractUnityTextAsset(bytes, out var name, out var script))
            {
                ScanUnityTextAssetContent(
                    name,
                    script,
                    source,
                    info.PathId,
                    entries,
                    cancellationToken);
            }
        }
    }

    private static byte[] ReadUnityObjectBytes(AssetsFileInstance assets, AssetFileInfo info)
    {
        var reader = assets.file.Reader;
        reader.Position = info.GetAbsoluteByteOffset(assets.file);
        return reader.ReadBytes((int)info.ByteSize);
    }

    internal static bool TryExtractUnityTextAsset(
        byte[] data,
        out string name,
        out byte[] script)
    {
        ArgumentNullException.ThrowIfNull(data);
        name = string.Empty;
        script = [];
        if (data.Length < 8)
        {
            return false;
        }

        var nameLength = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(0, 4));
        if (nameLength < 0
            || nameLength > MaximumCatalogTextChars
            || 4 + nameLength > data.Length)
        {
            return false;
        }

        try
        {
            name = StrictUtf8.GetString(data, 4, nameLength);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        var scriptLengthOffset = Align4(4 + nameLength);
        if (scriptLengthOffset > data.Length - 4)
        {
            return false;
        }

        var scriptLength = BinaryPrimitives.ReadInt32LittleEndian(
            data.AsSpan(scriptLengthOffset, 4));
        if (scriptLength < 0
            || scriptLength > MaximumTextFileBytes
            || scriptLengthOffset + 4 > data.Length - scriptLength)
        {
            return false;
        }

        script = data.AsSpan(scriptLengthOffset + 4, scriptLength).ToArray();
        name = NormalizeText(name);
        return true;
    }

    private static int Align4(int value) => (value + 3) & ~3;

    internal static void ScanUnityTextAssetContent(
        string name,
        byte[] script,
        string source,
        long pathId,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        var text = DecodeUtf8Text(script);
        if (!string.IsNullOrEmpty(text) && CreatorCsv.ReadUnityDisplayTable(name,text,cancellationToken,
            (value,row,column)=>AddCandidate(entries,InferKind(name,value,"text"),value,
                $"TextAsset:{name}",source,$"PathID:{pathId}/m_Script/row:{row}/column:{column}")))return;
        if (name.Length > 0)
        {
            AddCandidate(
                entries,
                "name",
                name,
                "TextAsset:name",
                source,
                $"PathID:{pathId}/m_Name");
        }

        if (text is null || text.Length == 0)
        {
            return;
        }

        var extension = Path.GetExtension(name);
        var context = $"TextAsset:{name}";
        var nodePrefix = $"PathID:{pathId}/m_Script";
        if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
            || text.TrimStart().StartsWith('{')
            || text.TrimStart().StartsWith('['))
        {
            try
            {
                using var document = JsonDocument.Parse(text, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                    MaxDepth = 256,
                });
                AddJsonStringLeaves(
                    document.RootElement,
                    "$",
                    "text",
                    context,
                    source,
                    entries,
                    parseNestedJsonStrings: false,
                    depth: 0);
                return;
            }
            catch (JsonException)
            {
            }
        }

        using var reader = new StringReader(text);
        var lineNumber = 0;
        while (reader.ReadLine() is { } line)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lineNumber++;
            if (extension.Equals(".csv", StringComparison.OrdinalIgnoreCase))
            {
                var column = 0;
                foreach (var value in ParseCsvLine(line))
                {
                    AddCandidate(
                        entries,
                        InferKind(name, value, "text"),
                        value,
                        context,
                        source,
                        $"{nodePrefix}/row:{lineNumber}/column:{column++}");
                }
            }
            else
            {
                var value = line;
                if (extension is ".yaml" or ".yml")
                {
                    value = StripLineComment(value, '#').Trim();
                    var colon = FindDelimiterOutsideQuotes(value, ':');
                    if (colon >= 0)
                    {
                        value = value[(colon + 1)..].Trim();
                    }

                    value = TrimMatchingQuotes(value);
                }

                AddCandidate(
                    entries,
                    InferKind(name, value, "text"),
                    value,
                    context,
                    source,
                    $"{nodePrefix}/line:{lineNumber}");
            }
        }
    }

    internal static IReadOnlyList<(int Offset, string Text)> ExtractAlignedUtf8Strings(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var result = new List<(int Offset, string Text)>();
        for (var offset = 0; offset <= data.Length - 8; offset += 4)
        {
            var length = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4));
            if (length is < 1 or > MaximumCatalogTextChars || offset + 4 > data.Length - length)
            {
                continue;
            }

            string text;
            try
            {
                text = NormalizeText(StrictUtf8.GetString(data, offset + 4, length));
            }
            catch (DecoderFallbackException)
            {
                continue;
            }

            if (IsPlayerVisibleCandidate(text))
            {
                result.Add((offset, text));
            }
        }

        return result;
    }

    private static bool IsUnityFsBundle(string path)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                8,
                FileOptions.SequentialScan);
            Span<byte> signature = stackalloc byte[7];
            return stream.Read(signature) == signature.Length
                   && signature.SequenceEqual("UnityFS"u8);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static bool IsSerializedUnityFileName(string name)
    {
        var fileName = Path.GetFileName(name.Replace('\\', '/'));
        // CAB-prefixed streams also contain raw texture/audio payloads. These
        // companions are not serialized assets; the library returns null for them.
        if (fileName.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".resource", StringComparison.OrdinalIgnoreCase)) return false;
        return fileName.EndsWith(".assets", StringComparison.OrdinalIgnoreCase)
               || fileName.StartsWith("CAB-", StringComparison.OrdinalIgnoreCase)
               || fileName.Equals("globalgamemanagers", StringComparison.OrdinalIgnoreCase)
               || UnityBundleLevelRegex.IsMatch(fileName);
    }

    private static string RpgMakerWebRoot(string root, string dataDirectory) =>
        string.Equals(
            Path.GetFileName(dataDirectory.TrimEnd(Path.DirectorySeparatorChar)),
            "data",
            StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(dataDirectory) ?? root
            : dataDirectory;

    private static bool IsRpgMakerMapBackup(string dataRoot, string path)
    {
        // The built-in map loader uses data/Map<number>.json. A numeric map
        // name with an extra suffix is an editor copy, not that runtime map.
        // Do not reject MapInfos, MapNames, or plugin-owned JSON/subdirectories.
        if (!string.Equals(Path.GetDirectoryName(path), dataRoot, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var name = Path.GetFileNameWithoutExtension(path);
        return name.Length > 3
            && name.StartsWith("Map", StringComparison.OrdinalIgnoreCase)
            && char.IsAsciiDigit(name[3])
            && !RpgMapFileRegex.IsMatch(name);
    }

    private static bool IsRpgMakerTilesetDescription(string webRoot, string path)
    {
        if (!Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var relative = Path.GetRelativePath(webRoot, path);
        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        // RPG Maker ships editor tile-name tables beside the images. Keep
        // external story/Credits TXT files and similarly named folders elsewhere.
        return segments.Length >= 3
            && segments[0].Equals("img", StringComparison.OrdinalIgnoreCase)
            && segments[1].Equals("tilesets", StringComparison.OrdinalIgnoreCase);
    }

    private static void ScanRpgMaker(
        string root,
        string dataDirectory,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        var webRoot = RpgMakerWebRoot(root, dataDirectory);
        var dataRoot = Directory.Exists(Path.Combine(webRoot, "data"))
            ? Path.Combine(webRoot, "data")
            : dataDirectory;

        // Read the manifest once before forking data workers. Retain the
        // original catalog discovery order (database rows before plugins).
        var pluginRows = new List<CatalogEntry>();
        var enabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var disabled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pluginsFile = Path.Combine(webRoot, "js", "plugins.js");
        if (File.Exists(pluginsFile))
        {
            ScanRpgMakerPluginParameters(root, pluginsFile, pluginRows, enabled, disabled, cancellationToken);
        }

        if (Directory.Exists(dataRoot))
            ScanRpgMakerData(root, dataRoot, entries, CatalogCachePlan.Current, cancellationToken, enabled);
        foreach (var row in pluginRows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            entries.Add(row);
        }

        var pluginDirectory = Path.Combine(webRoot, "js", "plugins");
        if (!Directory.Exists(pluginDirectory))
        {
            return;
        }

        foreach (var path in EnumerateFiles(pluginDirectory, cancellationToken)
                     .Where(path => string.Equals(
                         Path.GetExtension(path),
                         ".js",
                         StringComparison.OrdinalIgnoreCase)))
        {
            var plugin = Path.ChangeExtension(Path.GetRelativePath(pluginDirectory, path), null).Replace('\\', '/');
            // With a manifest, loose .js files can be obsolete copies or
            // examples. Keep the standalone fallback for projects without it.
            if ((enabled.Count != 0 || disabled.Count != 0) && !enabled.Contains(plugin)
                || plugin.Equals("TranslatorLab_RPGMaker", StringComparison.OrdinalIgnoreCase)) continue;
            ScanObviousJavaScriptTextCalls(root, path, entries, cancellationToken);
        }
    }

    // Each map/database is independent. Keep only one bounded window of
    // unsorted file results, then merge in discovery order before plugins.
    internal static void ScanRpgMakerData(string root, string dataRoot, ICollection<CatalogEntry> entries,
        CatalogCachePlan plan, CancellationToken token, IReadOnlySet<string>? enabled = null)
    {
        void ScanFile(string path, ICollection<CatalogEntry> rows)
        {
            var database = Path.GetFileNameWithoutExtension(path);
            var plugin = RpgMakerDisplayPlugin.None;
            if (enabled != null && string.Equals(Path.GetDirectoryName(path), dataRoot, StringComparison.OrdinalIgnoreCase))
            {
                if (enabled.Contains("EventInformation") && RpgMapFileRegex.IsMatch(database))
                    plugin = RpgMakerDisplayPlugin.EventInformation;
                else if (enabled.Contains("FTKR_SkillTreeSystem") && database.Equals("Skills", StringComparison.OrdinalIgnoreCase))
                    plugin = RpgMakerDisplayPlugin.SkillTree;
            }
            ScanRpgMakerJson(root, path, database, plugin, rows, token);
        }

        var files = new List<string>();
        long bytes = 0;
        var workers = Math.Clamp(plan.Workers, 1, 6);
        // Allow room for the UTF-8 input plus parser metadata. File size
        // estimates guide concurrency, not the maximum accepted file size.
        int window = workers > 1 ? plan.L3WindowBytes / 2 : 0;
        void Flush()
        {
            if (files.Count == 0) return;
            if (files.Count == 1 || bytes < plan.L2BlockBytes)
            {
                foreach (var file in files)
                    ScanFile(file, entries);
            }
            else
            {
                var results = new List<CatalogEntry>[files.Count];
                Parallel.For(0, files.Count, new ParallelOptions
                {
                    CancellationToken = token,
                    MaxDegreeOfParallelism = workers
                }, i =>
                {
                    var rows = results[i] = new List<CatalogEntry>();
                    ScanFile(files[i], rows);
                });
                foreach (var rows in results)
                {
                    foreach (var row in rows)
                    {
                        token.ThrowIfCancellationRequested();
                        entries.Add(row);
                    }
                }
            }
            bytes = 0;
            files.Clear();
        }

        token.ThrowIfCancellationRequested();
        foreach (var path in EnumerateFiles(dataRoot, token))
        {
            if (!string.Equals(Path.GetExtension(path), ".json", StringComparison.OrdinalIgnoreCase)
                || IsRpgMakerMapBackup(dataRoot, path)) continue;

            long size;
            try { size = new FileInfo(path).Length; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { continue; }
            if (size > MaximumTextFileBytes) continue;
            // Cap the number of tiny files too. Oversized windows fall
            // back to parsing just that file, never splitting its contents.
            if (files.Count >= workers * 8 || bytes + size > window) Flush();
            if (size >= window)
            {
                ScanFile(path, entries);
                continue;
            }
            bytes += size;
            files.Add(path);
        }
        Flush();
    }

    private static void ScanRpgMakerJson(
        string root,
        string path,
        string databaseName,
        RpgMakerDisplayPlugin plugin,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                64 * 1024,
                FileOptions.SequentialScan);
            // The input could have changed since directory enumeration.
            if (stream.Length > MaximumTextFileBytes) return;
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 256,
            });
            var source = RelativeSource(root, path);
            WalkRpgMakerJson(
                document.RootElement,
                "$",
                databaseName,
                plugin,
                source,
                entries,
                cancellationToken);
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or JsonException)
        {
        }
    }

    private static void WalkRpgMakerJson(
        JsonElement element,
        string jsonPath,
        string databaseName,
        RpgMakerDisplayPlugin plugin,
        string source,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                if (element.TryGetProperty("code", out var codeElement)
                    && codeElement.ValueKind == JsonValueKind.Number
                    && codeElement.TryGetInt32(out var code)
                    && element.TryGetProperty("parameters", out var parameters)
                    && parameters.ValueKind == JsonValueKind.Array)
                {
                    ScanRpgMakerEventCommand(
                        code,
                        parameters,
                        jsonPath,
                        source,
                        entries);
                    // Remaining command fields describe the editor or control flow.
                    return;
                }

                foreach (var property in element.EnumerateObject())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var name = property.Name;
                    var steps = string.Equals(databaseName, "Quests", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(name, "steps", StringComparison.OrdinalIgnoreCase);
                    var visible = IsRpgMakerVisibleProperty(databaseName, name);
                    if (!steps && !visible && property.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                        continue;
                    var propertyPath = JsonPropertyPath(jsonPath, name);
                    if (plugin == RpgMakerDisplayPlugin.EventInformation && name == "list"
                        && property.Value.ValueKind == JsonValueKind.Array
                        && Regex.IsMatch(jsonPath, @"\A\$\.events\[[0-9]+\]\.pages\[[0-9]+\]\z", RegexOptions.CultureInvariant))
                        ScanRpgMakerEventInformation(property.Value, propertyPath, source, entries, cancellationToken);
                    if (plugin == RpgMakerDisplayPlugin.SkillTree && name == "description"
                        && property.Value.ValueKind == JsonValueKind.String
                        && Regex.IsMatch(jsonPath, @"\A\$\[[0-9]+\]\z", RegexOptions.CultureInvariant))
                        ScanRpgMakerSkillLines(property.Value.GetString()!, propertyPath, source, entries, cancellationToken);
                    if (steps)
                    {
                        ScanRpgMakerQuestSteps(property.Value, propertyPath, source, entries);
                        continue;
                    }

                    if (visible)
                    {
                        // Use the field's display role even for one-word labels and
                        // templates. The generic guesser treats message1 as a dialogue.
                        var kind = RpgMakerFieldKind(databaseName, name);
                        AddJsonStringLeaves(property.Value, propertyPath, kind,
                            $"{databaseName}:{name}", source, entries,
                            parseNestedJsonStrings: false, depth: 0, fixedKind: kind);
                    }
                    else
                    {
                        WalkRpgMakerJson(
                            property.Value,
                            propertyPath,
                            databaseName,
                            plugin,
                            source,
                            entries,
                            cancellationToken);
                    }
                }

                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    // Map tile arrays can contain millions of scalar cells. Only
                    // containers can introduce a field or command here. Visible
                    // fields, including arrays of strings, use AddJsonStringLeaves.
                    var position = index++;
                    if (item.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        continue;
                    }
                    WalkRpgMakerJson(
                        item,
                        $"{jsonPath}[{position}]",
                        databaseName,
                        plugin,
                        source,
                        entries,
                        cancellationToken);
                }

                break;
        }
    }

    private static bool IsRpgMakerVisibleProperty(string databaseName, string propertyName)
    {
        if (RpgVisibleArrayProperties.Contains(propertyName))
        {
            return string.Equals(databaseName, "System", StringComparison.OrdinalIgnoreCase);
        }

        if (string.Equals(propertyName, "name", StringComparison.OrdinalIgnoreCase))
        {
            return RpgNameDatabaseFiles.Contains(databaseName);
        }

        return propertyName.Equals("description", StringComparison.OrdinalIgnoreCase)
               || string.Equals(databaseName, "Quests", StringComparison.OrdinalIgnoreCase)
                   && propertyName.Equals("desc", StringComparison.OrdinalIgnoreCase)
               || propertyName.Equals("displayName", StringComparison.OrdinalIgnoreCase)
               || propertyName.Equals("gameTitle", StringComparison.OrdinalIgnoreCase)
               || propertyName.Equals("currencyUnit", StringComparison.OrdinalIgnoreCase)
               || propertyName.Equals("help", StringComparison.OrdinalIgnoreCase)
               || propertyName.Equals("message", StringComparison.OrdinalIgnoreCase)
               || propertyName.Equals("message1", StringComparison.OrdinalIgnoreCase)
               || propertyName.Equals("message2", StringComparison.OrdinalIgnoreCase)
               || propertyName.Equals("message3", StringComparison.OrdinalIgnoreCase)
               || propertyName.Equals("message4", StringComparison.OrdinalIgnoreCase)
               || propertyName.Equals("nickname", StringComparison.OrdinalIgnoreCase)
               || propertyName.Equals("profile", StringComparison.OrdinalIgnoreCase)
               || propertyName.Equals("text", StringComparison.OrdinalIgnoreCase)
               || propertyName.Equals("title", StringComparison.OrdinalIgnoreCase)
               || propertyName.Equals("tooltip", StringComparison.OrdinalIgnoreCase);
    }

    private static void ScanRpgMakerQuestSteps(
        JsonElement steps,
        string jsonPath,
        string source,
        ICollection<CatalogEntry> entries)
    {
        if (steps.ValueKind != JsonValueKind.Array) return;
        var index = 0;
        foreach (var step in steps.EnumerateArray())
        {
            if (step.ValueKind == JsonValueKind.Array
                && TryGetJsonArrayElement(step, 0, out var textElement)
                && textElement.ValueKind == JsonValueKind.String)
            {
                var text = textElement.GetString() ?? string.Empty;
                // The quest editor uses these literal placeholders for unused rows.
                if (!(text.StartsWith('<') && text.EndsWith('>')))
                {
                    AddCandidate(
                        entries,
                        "description",
                        text,
                        "Quests:steps",
                        source,
                        $"{jsonPath}[{index}][0]", rpgMakerEvent: true);
                }
            }

            index++;
        }
    }

    private static void ScanRpgMakerEventCommand(
        int code,
        JsonElement parameters,
        string jsonPath,
        string source,
        ICollection<CatalogEntry> entries)
    {
        switch (code)
        {
            case 101:
                // MZ stores the optional speaker name at index four. Face name,
                // face index, background and position are non-text controls.
                AddJsonArrayString(parameters, 4, "name", "event:show-text", source, jsonPath, entries);
                break;
            case 401:
                if (TryGetJsonArrayElement(parameters, 0, out var line) && line.ValueKind == JsonValueKind.String)
                    AddRpgMakerLine(line.GetString()!, "event:show-text", source, $"{jsonPath}.parameters[0]", entries);
                break;
            case 102:
                if (TryGetJsonArrayElement(parameters, 0, out var choices)
                    && choices.ValueKind == JsonValueKind.Array)
                {
                    var choiceIndex = 0;
                    foreach (var choice in choices.EnumerateArray())
                    {
                        if (choice.ValueKind == JsonValueKind.String)
                        {
                            AddCandidate(
                                entries,
                                "menu",
                                choice.GetString(),
                                "event:show-choices",
                                source,
                                $"{jsonPath}.parameters[0][{choiceIndex}]",
                                rpgMakerEvent: true);
                        }

                        choiceIndex++;
                    }
                }

                break;
            case 402:
                // Only command 102 presents a choice. 402 repeats its editor
                // caption and can still contain an old or unrelated label.
                break;
            case 105:
                // Scrolling-text header; the visible continuation is code 405.
                break;
            case 405:
                AddJsonArrayString(parameters, 0, "dialogue", "event:scrolling-text", source, jsonPath, entries);
                break;
            case 320:
                AddJsonArrayString(parameters, 1, "name", "event:change-name", source, jsonPath, entries);
                break;
            case 324:
                AddJsonArrayString(parameters, 1, "name", "event:change-nickname", source, jsonPath, entries);
                break;
            case 325:
                AddJsonArrayString(parameters, 1, "description", "event:change-profile", source, jsonPath, entries);
                break;
            case 356:
                if (TryGetJsonArrayElement(parameters, 0, out var mvCommand) && mvCommand.ValueKind == JsonValueKind.String)
                    ScanRpgMakerMvCommand(mvCommand.GetString()!, source, $"{jsonPath}.parameters[0]", entries);
                break;
            case 355:
            case 655:
                foreach (var parameter in parameters.EnumerateArray())
                {
                    if (parameter.ValueKind == JsonValueKind.String)
                    {
                        AddObviousJavaScriptText(
                            parameter.GetString() ?? string.Empty,
                            "event:script-call",
                            source,
                            jsonPath,
                            entries);
                    }
                }

                break;
            case 357:
                // MZ plugin command: plugin id, command id, editor label, args.
                if (TryGetJsonArrayElement(parameters, 3, out var arguments))
                {
                    ScanRpgMakerPluginFields(arguments, $"{jsonPath}.parameters[3]", "",
                        "event:plugin-command", source, entries);
                }

                break;
        }
    }

    private static void AddJsonArrayString(
        JsonElement array,
        int index,
        string kind,
        string context,
        string source,
        string jsonPath,
        ICollection<CatalogEntry> entries)
    {
        if (TryGetJsonArrayElement(array, index, out var value)
            && value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()!;
            if (kind == "name")
            {
                AddRpgMakerName(text, context, source, $"{jsonPath}.parameters[{index}]", entries);
                return;
            }
            AddCandidate(entries, kind, text, context, source, $"{jsonPath}.parameters[{index}]", rpgMakerEvent: true);
        }
    }

    private static bool TryGetJsonArrayElement(JsonElement array, int targetIndex, out JsonElement value)
    {
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            if (index++ == targetIndex)
            {
                value = item;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static void ScanRpgMakerPluginParameters(
        string root,
        string path,
        ICollection<CatalogEntry> entries,
        HashSet<string> enabled,
        HashSet<string> disabled,
        CancellationToken cancellationToken)
    {
        try
        {
            if (new FileInfo(path).Length > MaximumTextFileBytes)
            {
                return;
            }

            var javaScript = File.ReadAllText(path);
            var start = javaScript.IndexOf('[');
            var end = javaScript.LastIndexOf(']');
            if (start < 0 || end <= start)
            {
                return;
            }

            using var document = JsonDocument.Parse(
                javaScript.AsMemory(start, end - start + 1),
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip,
                    MaxDepth = 256,
                });
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var source = RelativeSource(root, path);
            var pluginIndex = 0;
            foreach (var plugin in document.RootElement.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (plugin.ValueKind != JsonValueKind.Object)
                {
                    pluginIndex++;
                    continue;
                }

                var pluginName = plugin.TryGetProperty("name", out var name)
                                 && name.ValueKind == JsonValueKind.String
                    ? SanitizeProvenance(name.GetString() ?? string.Empty)
                    : $"plugin-{pluginIndex}";
                if (plugin.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.False)
                    disabled.Add(pluginName);
                else
                {
                    enabled.Add(pluginName);
                    if (plugin.TryGetProperty("parameters", out var parameters))
                        ScanRpgMakerPluginFields(parameters, $"$[{pluginIndex}].parameters", "",
                            $"plugin:{pluginName}", source, entries);
                }

                pluginIndex++;
            }
        }
        catch (Exception exception) when (exception is IOException
                                          or UnauthorizedAccessException
                                          or JsonException)
        {
        }
    }

    private static void AddJsonStringLeaves(
        JsonElement element,
        string jsonPath,
        string kind,
        string context,
        string source,
        ICollection<CatalogEntry> entries,
        bool parseNestedJsonStrings,
        int depth,
        string? fixedKind = null)
    {
        if (depth > 32)
        {
            return;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                var text = element.GetString() ?? string.Empty;
                if (parseNestedJsonStrings && depth < 6 && TryParseNestedJson(text, out var nested))
                {
                    using (nested)
                    {
                        AddJsonStringLeaves(
                            nested.RootElement,
                            $"{jsonPath}:json",
                            kind,
                            context,
                            source,
                            entries,
                            parseNestedJsonStrings: true,
                            depth + 1,
                            fixedKind);
                    }
                }
                else
                {
                    AddCandidate(
                        entries,
                        fixedKind ?? InferKind(jsonPath, text, kind),
                        text,
                        context,
                        source,
                        jsonPath,
                        rpgMakerEvent: fixedKind != null);
                }

                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    AddJsonStringLeaves(
                        item,
                        $"{jsonPath}[{index++}]",
                        kind,
                        context,
                        source,
                        entries,
                        parseNestedJsonStrings,
                        depth + 1,
                        fixedKind);
                }

                break;
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    AddJsonStringLeaves(
                        property.Value,
                        JsonPropertyPath(jsonPath, property.Name),
                        fixedKind ?? InferKind(property.Name, string.Empty, kind),
                        context,
                        source,
                        entries,
                        parseNestedJsonStrings,
                        depth + 1,
                        fixedKind);
                }

                break;
        }
    }

    private static bool TryParseNestedJson(string text, out JsonDocument document)
    {
        document = null!;
        var trimmed = text.Trim();
        if (trimmed.Length < 2
            || (trimmed[0] != '{' || trimmed[^1] != '}')
            && (trimmed[0] != '[' || trimmed[^1] != ']'))
        {
            return false;
        }

        try
        {
            document = JsonDocument.Parse(trimmed, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 64,
            });
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static void ScanObviousJavaScriptTextCalls(
        string root,
        string path,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        try
        {
            if (new FileInfo(path).Length > MaximumTextFileBytes)
            {
                return;
            }

            var source = RelativeSource(root, path);
            var lineNumber = 0;
            bool blockComment = false;
            foreach (var line in File.ReadLines(path))
            {
                cancellationToken.ThrowIfCancellationRequested();
                lineNumber++;
                AddObviousJavaScriptText(line, $"plugin:{Path.GetFileNameWithoutExtension(path)}",
                    source, $"line:{lineNumber}", entries, ref blockComment);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static bool IsRenPyTranslationOutput(string relativePath)
    {
        var path = relativePath.Replace('\\', '/').TrimStart('/');
        var dataPath = path.StartsWith("game/", StringComparison.OrdinalIgnoreCase) ? path[5..] : path;
        return dataPath.StartsWith("tl/", StringComparison.OrdinalIgnoreCase)
            // Only the two font notices emitted by RenPyNativePackageService.
            || dataPath.Equals("fonts/live_translator/OFL.txt", StringComparison.OrdinalIgnoreCase)
            || dataPath.Equals("fonts/live_translator/NotoSans-OFL.txt", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(path).StartsWith("zz_live_translator_", StringComparison.OrdinalIgnoreCase)
            || Path.GetFileName(path).StartsWith("zz_translatorlab_", StringComparison.OrdinalIgnoreCase);
    }

    // Read data only: the primitive RPA index reader never resolves pickle globals.
    // A null payload is a compiled-only marker unless the creator requests raw compiled bytes.
    internal static IReadOnlyDictionary<string, byte[]?> ReadRenPySourceArchiveFiles(
        string archivePath, Func<string, bool> include, CancellationToken cancellationToken, bool includeCompiled = false)
    {
        using var stream = new FileStream(archivePath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 128 * 1024, FileOptions.RandomAccess);
        return ReadRenPyArchiveData(stream,include,cancellationToken,includeCompiled);
    }

    internal static IReadOnlyDictionary<string, byte[]?> ReadRenPyArchiveData(
        Stream stream, Func<string, bool> include, CancellationToken cancellationToken, bool includeCompiled)
    {
        var parts = ReadAsciiHeaderLine(stream, 256).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0] is not ("RPA-2.0" or "RPA-3.0")
            || !long.TryParse(parts[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var offset)
            || offset < stream.Position || offset >= stream.Length)
            throw new InvalidDataException("无法安全读取来源语言层：RPA 归档头无效。");
        uint key = 0;
        if (parts[0] == "RPA-3.0" && (parts.Length < 3
            || !uint.TryParse(parts[2], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out key)))
            throw new InvalidDataException("无法安全读取来源语言层：RPA 归档密钥无效。");
        stream.Position = offset;
        var index = new SafePickleIndexReader(ReadZlib(stream, MaximumTextFileBytes)).ReadIndex(strict: true);
        var result = new Dictionary<string, byte[]?>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var item in index.OrderBy(item => item.Key, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!include(item.Key)) continue;
            byte[]? bytes = null;
            if (item.Key.EndsWith(".rpy", StringComparison.OrdinalIgnoreCase) || (includeCompiled && item.Key.EndsWith(".rpyc", StringComparison.OrdinalIgnoreCase)))
            {
                bytes = ReadRpaEntry(stream, item.Value, key)
                    ?? throw new InvalidDataException("无法安全读取来源语言层：RPA 脚本范围无效。");
                total += bytes.LongLength;
                if (total > 128L * 1024 * 1024)
                    throw new InvalidDataException("来源语言层超出安全大小限制。");
            }
            if (!result.TryAdd(item.Key, bytes))
                throw new InvalidDataException("来源语言层存在大小写冲突的归档路径。");
        }
        return result;
    }

    private static RenPySourceLanguageLayer? SelectManualSourceLayer(string directory,string language,CancellationToken token)
    {
        var plan=RenPyLaunchLanguagePlan.Inspect(directory,language,token,"");
        if (plan.RuntimeOnly) throw new InvalidDataException(plan.Notice);
        return plan.Layer;
    }

    internal void ScanRenPy(
        string root,
        string dataDirectory,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(dataDirectory))
        {
            return;
        }

        var layer = _sourceLayer ?? (_sourceLanguage=="auto"
            ? AutoLanguageResolved ? null : RenPyAutoLanguage.Inspect(dataDirectory,"auto","",cancellationToken).Layer
            : string.IsNullOrWhiteSpace(_sourceLanguage) ? null
            : SelectManualSourceLayer(dataDirectory,_sourceLanguage,cancellationToken));
        var overlay=new RenPyCatalogOverlay(layer);
        var baseEntries = new List<CatalogEntry>();
        var playback = new RenPyCompiledMetadata.PlaybackBindings();
        var characterScope = new RenPySourceReader.CharacterDefinitions();
        foreach (var path in EnumerateFiles(dataDirectory, cancellationToken))
        {
            // Translation output is never input for another translation pass.
            if (IsRenPyTranslationOutput(Path.GetRelativePath(dataDirectory, path))) continue;
            var extension = Path.GetExtension(path);
            if (extension.Equals(".rpy", StringComparison.OrdinalIgnoreCase))
            {
                ScanRenPyFile(root, path, baseEntries, cancellationToken, characterScope);
            }
            else if (extension.Equals(".rpyc", StringComparison.OrdinalIgnoreCase))
            {
                ScanRenPyCompiledFile(root, path, baseEntries, cancellationToken, characterScope, overlay, playback);
            }
            else if (extension.Equals(".rpa", StringComparison.OrdinalIgnoreCase))
            {
                ScanRenPyArchive(root, path, baseEntries, cancellationToken, characterScope, overlay, playback);
            }
        }
        playback.RemoveMatches(baseEntries);
        characterScope.Resolve((text,source,node) =>
            AddCandidate(baseEntries,"name",text,"character",source,node), cancellationToken,
            (text,source,node) => AddCandidate(baseEntries,"name",text,"character-display",source,node));
        if (_nameSources!=null)
        {
            var names=baseEntries.Where(e=>e.Kind=="name").Select(e=>TextIdentity.Canonicalize(e.Text))
                .ToHashSet(StringComparer.Ordinal);
            characterScope.ResolveSavedNames(_nameSources,dataDirectory,(text,source,node)=>
            {
                if (names.Add(TextIdentity.Canonicalize(text)))
                    AddCandidate(baseEntries,"name",text,"character-display",source,node);
            },cancellationToken);
        }
        CollectScreenAlternatives(characterScope,baseEntries,cancellationToken);
        RemovePairedOccurrences(baseEntries);
        overlay.Apply(baseEntries,entries,cancellationToken);
    }

    // Loose bytecode can accompany archived source (and vice versa). Prefer
    // source for an identical occurrence, never collapse distinct script lines.
    private static void RemovePairedOccurrences(List<CatalogEntry> rows)
    {
        if (!rows.Any(row=>row.Context=="compiled-ast")) return;
        var paths = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        var compiled = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (paths.ContainsKey(row.Source)) continue;
            var path = row.Source[(row.Source.LastIndexOf('!')+1)..].TrimStart('.', '/');
            if (path.StartsWith("game/",StringComparison.OrdinalIgnoreCase)) path=path[5..];
            if (path.EndsWith(".rpyc",StringComparison.OrdinalIgnoreCase))
            {
                path=path[..^1];
                compiled.Add(path);
            }
            paths.Add(row.Source,path.ToUpperInvariant());
        }
        var source = new HashSet<(string Path,string Node,string Kind,string Text)>();
        foreach (var row in rows)
        {
            if (!row.Source.EndsWith(".rpy",StringComparison.OrdinalIgnoreCase)) continue;
            var path=paths[row.Source];
            if (compiled.Contains(path))
                source.Add((path,row.Node,row.Kind,TextIdentity.Canonicalize(row.Text)));
        }
        if (source.Count>0)
            rows.RemoveAll(row=>row.Context=="compiled-ast" &&
                source.Contains((paths[row.Source],row.Node,row.Kind,TextIdentity.Canonicalize(row.Text))));
    }

    private static void ScanRenPyFile(
        string root,
        string path,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken,
        RenPySourceReader.CharacterDefinitions characterScope)
    {
        try
        {
            if (new FileInfo(path).Length > MaximumTextFileBytes)
            {
                return;
            }

            ScanRenPyLines(
                File.ReadLines(path),
                RelativeSource(root, path),
                Path.GetFileNameWithoutExtension(path),
                entries,
                cancellationToken, characterScope:characterScope);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static void ScanRenPyLines(
        IEnumerable<string> lines,
        string source,
        string initialContext,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken,
        int lineOffset = 0,
        RenPySourceReader.CharacterDefinitions? characterScope = null)
    {
        using var iterator = lines.GetEnumerator();
        bool readNames = !IsRenPyTranslationOutput(source[(source.LastIndexOf('!') + 1)..]);
        var declarations = characterScope ?? new RenPySourceReader.CharacterDefinitions();
        int chapter = 0, lastLine = -1, sequence = 0, choiceMenu = 0, choiceFlow = 0;
        RenPySourceReader.Scan(() => iterator.MoveNext() ? iterator.Current : null, initialContext,
            cancellationToken, (text, kind, context, number) =>
            {
                var story = kind is "dialogue" or "menu" && !context.StartsWith("screen:", StringComparison.Ordinal);
                sequence = number == lastLine ? sequence + 1 : 0;
                lastLine = number;
                AddCandidate(entries, kind, text, context, source, $"line:{lineOffset + number}",
                    storyChapter: story ? chapter : 0, storySequence: story ? sequence : 0, renPyDisplay:true,
                    choiceMenu: kind=="menu" && story ? choiceMenu : 0, choiceFlow: story ? choiceFlow : 0);
            }, enterLabel: line => chapter = lineOffset + line,
            includeCharacterNames: readNames, characterScope:declarations, characterSource:source, characterOffset:lineOffset,
            choiceMenu: line => choiceMenu = line > 0 ? lineOffset + line : 0,
            choiceFlow: line => choiceFlow = line > 0 ? lineOffset + line : 0,
            chat: readNames ? entries.Add : null);
        if (readNames && characterScope == null)
        {
            declarations.Resolve((text,file,node) => AddCandidate(entries,"name",text,"character",file,node), cancellationToken,
                (text,file,node) => AddCandidate(entries,"name",text,"character-display",file,node));
            CollectScreenAlternatives(declarations,entries,cancellationToken);
        }
    }

    private static void CollectScreenAlternatives(RenPySourceReader.CharacterDefinitions scope,
        ICollection<CatalogEntry> entries,CancellationToken token) =>
        scope.ResolveScreenAlternatives((text,file,line) =>
            AddCandidate(entries,"ui",text,"screen:substitute",file,$"line:{line}",renPyDisplay:true),token);

    private void ScanRenPyArchive(
        string root,
        string archivePath,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken,
        RenPySourceReader.CharacterDefinitions characterScope,
        RenPyCatalogOverlay overlay,
        RenPyCompiledMetadata.PlaybackBindings playback)
    {
        var archiveSource = RelativeSource(root, archivePath);
        try
        {
            using var stream = new FileStream(
                archivePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                128 * 1024,
                FileOptions.RandomAccess);
            var header = ReadAsciiHeaderLine(stream, 256);
            var parts = header.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2
                || parts[0] is not ("RPA-2.0" or "RPA-3.0")
                || !long.TryParse(
                    parts[1],
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture,
                    out var indexOffset)
                || indexOffset < stream.Position
                || indexOffset >= stream.Length)
            {
                ReportDiagnostic(archiveSource, "rpa", "invalid_archive_header");
                return;
            }

            uint key = 0;
            if (parts[0] == "RPA-3.0"
                && (parts.Length < 3
                    || !uint.TryParse(
                        parts[2],
                        NumberStyles.AllowHexSpecifier,
                        CultureInfo.InvariantCulture,
                        out key)))
            {
                ReportDiagnostic(archiveSource, "rpa", "invalid_archive_header");
                return;
            }

            stream.Position = indexOffset;
            var indexBytes = ReadZlib(stream, MaximumTextFileBytes);
            var index = new SafePickleIndexReader(indexBytes).ReadIndex();
            var archiveUi = overlay.HasLayer ? null : ReadArchiveUi(stream,index,key,archiveSource,cancellationToken);
            foreach (var pair in index.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsRenPyTranslationOutput(pair.Key)) continue;
                var extension = Path.GetExtension(pair.Key);
                if (!extension.Equals(".rpy", StringComparison.OrdinalIgnoreCase)
                    && !extension.Equals(".rpyc", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var source = $"{archiveSource}!{pair.Key.Replace('\\', '/')}";
                try
                {
                    var content = ReadRpaEntry(stream, pair.Value, key);
                    if (content is null)
                    {
                        ReportDiagnostic(source, "rpa-entry", "invalid_archive_entry");
                        continue;
                    }

                    if (extension.Equals(".rpy", StringComparison.OrdinalIgnoreCase))
                    {
                        var text = DecodeUtf8Text(content);
                        if (text is null)
                        {
                            ReportDiagnostic(source, "rpa-entry", "invalid_utf8");
                            continue;
                        }

                        using var reader = new StringReader(text);
                        ScanRenPyLines(
                            ReadStringReaderLines(reader),
                            source,
                            $"archive:{Path.GetFileNameWithoutExtension(pair.Key)}",
                            entries,
                            cancellationToken, characterScope:characterScope);
                    }
                    else
                    {
                        ScanRenPyCompiledBytes(content, source, entries, cancellationToken,
                            !index.ContainsKey(pair.Key[..^1]), characterScope, overlay, playback, archiveUi);
                    }
                }
                catch (Exception exception) when (IsRecoverableCatalogException(exception))
                {
                    ReportDiagnostic(
                        source,
                        "rpa-entry",
                        ClassifyCatalogFailure(exception));
                }
            }
            archiveUi?.Finish(entries,cancellationToken);
        }
        catch (Exception exception) when (IsRecoverableCatalogException(exception))
        {
            ReportDiagnostic(
                archiveSource,
                "rpa",
                ClassifyCatalogFailure(exception));
        }
    }

    private void ScanRenPyCompiledFile(
        string root,
        string path,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken,
        RenPySourceReader.CharacterDefinitions characterScope,
        RenPyCatalogOverlay overlay,
        RenPyCompiledMetadata.PlaybackBindings playback)
    {
        var source = RelativeSource(root, path);
        try
        {
            if (new FileInfo(path).Length > MaximumTextFileBytes)
            {
                ReportDiagnostic(source, "rpyc", "file_too_large");
                return;
            }

            ScanRenPyCompiledBytes(
                File.ReadAllBytes(path),
                source,
                entries,
                cancellationToken, !File.Exists(path[..^1]), characterScope, overlay, playback);
        }
        catch (Exception exception) when (IsRecoverableCatalogException(exception))
        {
            ReportDiagnostic(
                source,
                "rpyc",
                ClassifyCatalogFailure(exception));
        }
    }

    internal IReadOnlyList<RenPyCompiledDialogue.Visible> CompiledLanguageRows(
        byte[] bytes,string source,string name,CancellationToken token)
    {
        foreach (var (slot,payload) in ReadRpc2Payloads(bytes,source))
        {
            if (slot is not (1 or null or 2)) continue;
            token.ThrowIfCancellationRequested();
            using var stream=new MemoryStream(payload,false);
            var rows=RenPyCompiledDialogue.ReadVisible(ReadZlib(stream,MaximumTextFileBytes),token,translationLanguage:name);
            if(rows.Count>0) return rows;
        }
        return [];
    }

    internal IReadOnlyList<string> CreatorDialogue(byte[] bytes, string source, CancellationToken token)
    {
        foreach(var (slot,payload) in ReadRpc2Payloads(bytes,source))
        {
            if(slot is not (1 or null or 2))continue;
            using var compressed=new MemoryStream(payload,false);
            var dialogue=RenPyCompiledDialogue.Read(ReadZlib(compressed,MaximumTextFileBytes),token);
            if(dialogue.Count!=0)return dialogue;
        }
        return Array.Empty<string>();
    }

    private void ScanRenPyCompiledBytes(
        byte[] bytes,
        string source,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken,
        bool includeStructure,
        RenPySourceReader.CharacterDefinitions characterScope,
        RenPyCatalogOverlay overlay,
        RenPyCompiledMetadata.PlaybackBindings playback, ArchiveUi? archiveUi = null)
    {
        HashSet<string>? structured = null;
        ScreenExpressions? bindings = null;
        foreach (var (slot, payload) in ReadRpc2Payloads(bytes, source))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var payloadNode = slot is null ? "payload" : $"rpc2:{slot.Value}";
            try
            {
                byte[] pickle;
                try
                {
                    using var compressed = new MemoryStream(payload, writable: false);
                    pickle = ReadZlib(compressed, MaximumTextFileBytes);
                }
                catch (InvalidDataException)
                {
                    pickle = payload;
                }

                // RPC2 slot 2 contains the engine's assigned dialogue IDs.
                // Join only on this file's exact line and text, never by ordinal.
                if (includeStructure && structured!=null && slot==2 && overlay.HasLayer)
                {
                    try
                    {
                        overlay.IndexIds(source,RenPyCompiledDialogue.ReadVisible(pickle,cancellationToken,catalogLanguages:true));
                    }
                    catch (Exception error) when (IsRecoverableCatalogException(error))
                    {
                        // Retain slot 1 if no safe metadata is available.
                    }
                }
                if (includeStructure && structured is null && slot is null or 1 or 2)
                {
                    try
                    {
                        List<(string Name,string Body,int Line)>? chats = slot == 1 && pickle.Length <= 512 * 1024
                            && RenPyCompiledChat.IsCandidate(source) ? [] : null;
                        var pending = archiveUi == null ? null : new ScreenExpressions();
                        var visible = RenPyCompiledDialogue.ReadVisible(pickle, cancellationToken, chatDefinitions:chats,
                            includeCharacters: !IsRenPyTranslationOutput(source[(source.LastIndexOf('!') + 1)..]),
                            characterScope:characterScope,characterSource:source,catalogLanguages:true,
                            screenExpressions:pending);
                        if (pending!=null && !visible.Any(v=>v.Language!=null))
                        {
                            bindings=pending;
                            archiveUi!.Collect(source,bindings,cancellationToken);
                        }
                        if (overlay.HasLayer) overlay.IndexIds(source,visible);
                        if (visible.Any(v=>v.Language!=null))
                        {
                            structured=new(StringComparer.Ordinal);
                            overlay.Collect(source,visible,structured);
                            visible=visible.Where(v=>v.Language==null).ToArray();
                        }
                        // A slot containing only definitions must not hide the actual
                        // dialogue AST or a compiled chat in a later payload.
                        foreach (var actor in visible.Where(r => r.Kind == "name"))
                        {
                            var node = actor.Line > 0 ? $"line:{actor.Line}" : $"pickle@0x{actor.Offset:X}";
                            AddCandidate(entries,"name",actor.Text,actor.DisplayOnly?"character-display":"character",source,node);
                        }
                        IReadOnlyList<RenPyCompiledDialogue.Visible> rows = visible.Any(r => r.Kind == "name")
                            ? visible.Where(r => r.Kind != "name").ToArray() : visible;
                        if (rows.Count == 0 && chats is [var definition] &&
                            RenPyCompiledChat.Read(source, definition, cancellationToken) is { Count: > 0 } messages)
                        {
                            foreach (var message in messages) entries.Add(message);
                            return;
                        }
                        if (rows.Count > 0)
                        {
                            structured ??= new(StringComparer.Ordinal);
                            string? lastPosition = null;
                            int sequence = 0;
                            foreach (var row in rows)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                var normalized = NormalizeText(row.Text);
                                if (!IsPlayerVisibleCandidate(normalized) && !(IsStructurallyValidText(normalized)
                                    && RenPySourceReader.VisibleDisplayException(row.Kind,normalized))
                                    && !(row.Kind=="menu" && row.StoryChapter>=0 && RenPyTextProtector.DisplayControlOnly(normalized))) continue;
                                var position = row.Line > 0 ? $"line:{row.Line}" : $"pickle@0x{row.Offset:X}";
                                sequence = position == lastPosition ? sequence + 1 : 0;
                                lastPosition = position;
                                entries.Add(new CatalogEntry(row.Kind, normalized, "compiled-ast", source, position)
                                {
                                    StoryChapter = row.StoryChapter,
                                    ChoiceFlow = row.ChoiceFlow,
                                    StorySequence = sequence,
                                    ChoiceMenu = row.Kind=="menu" && row.StoryChapter>=0 ? Math.Max(0,row.Line) : 0
                                });
                                structured.Add(normalized);
                            }
                        }
                    }
                    catch (Exception error) when (IsRecoverableCatalogException(error))
                    {
                        // Older payloads and partial graphs still use the bounded literal reader.
                    }
                }

                foreach (var (offset, text, marked, spoken) in ExtractSafePickleStrings(
                             pickle, source, payloadNode, cancellationToken))
                {
                    if (structured?.Contains(text)==true || bindings?.Hidden.Contains(text)==true) continue;
                    // Deferred parse errors can themselves quote a text call.
                    // Isolate the whole report before looking for nested literals.
                    if (DiagnosticTextPolicy.IsRenPyParseReport(text))
                    {
                        OnEngineDiagnostic?.Invoke(new(NormalizeText(text), source, $"pickle@0x{offset:X}"));
                        continue;
                    }
                    if (marked < 0)
                    {
                        ScanRenPyCompiledCodeContainer(text, offset, source, entries, overlay.Language, includeStructure,
                            cancellationToken, mixed:true, displayCalls:marked==-2);
                        continue;
                    }
                    if (marked > 0)
                    {
                        AddCandidate(entries, spoken?"dialogue":"ui", text, "compiled-marked", source, $"pickle@0x{offset:X}/marked:{marked}");
                        continue;
                    }
                    if (TryReadWholeRenPyStringLiteral(text, out var literal))
                    {
                        // A playback command and its raw audio argument can
                        // occupy separate pickle entries in the same file.
                        if (structured?.Contains(NormalizeText(literal)) == true
                            || RenPyPlaybackClip.IsMatch(literal)) continue;
                        AddCandidate(
                            entries,
                            "ui",
                            literal,
                            $"compiled:{Path.GetFileName(source)}",
                            source,
                            RenPyCompiledMetadata.IsScreenKey(source, literal)
                                || literal.StartsWith("K_", StringComparison.Ordinal) && RenPyCompiledMetadata.IsPotentialAsset(literal)
                                ? $"pickle@0x{offset:X}/literal:1" : $"pickle@0x{offset:X}");
                        continue;
                    }

                    if (ScanRenPyCompiledCodeContainer(
                            text,
                            offset,
                            source,
                            entries, overlay.Language, includeStructure, cancellationToken))
                    {
                        continue;
                    }

                    var candidate = text.AsSpan().TrimStart();
                    if (!candidate.IsEmpty && (candidate[0] is '\'' or '"'
                        || candidate.Length > 1 && (candidate[0] is 'u' or 'U') && (candidate[1] is '\'' or '"')))
                    {
                        // A quote-prefixed value that was not a whole literal is
                        // an SL2/Python expression ("..." % value, concatenation,
                        // .format, and so on), not the final visible sentence.
                        continue;
                    }

                    // Compiled Ren'Py pickles contain thousands of AST field and
                    // Screen Language class names (Text, Screen, style, xalign,
                    // and so on). A quoted SL2 expression is handled above;
                    // unresolved one-word content is learned from the visible
                    // Text runtime instead of spending catalog work on metadata.
                    if (bindings?.Raw.Contains(text)==true || structured?.Contains(text) == true || BareIdentifierRegex.IsMatch(text)
                        || RenPyTimedCommand.IsMatch(text))
                    {
                        continue;
                    }

                    var kind = InferKind("renpy-compiled", text, "script");
                    if (RenPyCompiledMetadata.IsUnboundExpression(kind, text))
                    {
                        if (kind == "script") playback.RecordCommand(source, offset, text);
                        continue;
                    }
                    AddCandidate(
                        entries,
                        kind,
                        text,
                        $"compiled:{Path.GetFileName(source)}",
                        source,
                        $"pickle@0x{offset:X}");
                }
            }
            catch (Exception exception) when (IsRecoverableCatalogException(exception))
            {
                ReportDiagnostic(
                    source,
                    "rpyc-payload",
                    ClassifyCatalogFailure(exception),
                    payloadNode);
            }
        }
    }

    private static bool IsWordApostrophe(string text, int quote) =>
        quote > 0 && text[quote] == '\'' && char.IsAsciiLetter(text[quote - 1])
        && ContractionSuffix.IsMatch(text.AsSpan(quote + 1));

    private static bool ScanRenPyCompiledCodeContainer(
        string text,
        int offset,
        string source,
        ICollection<CatalogEntry> entries, string? language, bool includeStructure, CancellationToken cancellationToken,
        bool mixed=false, bool displayCalls=false)
    {
        var quoted = ExtractQuotedTexts(text);
        var phoneCalls = RenPySourceReader.PhoneCallRanges(text, source, offset,
            includeStructure ? entries.Add : null, cancellationToken);
        if (phoneCalls == null && !LooksLikeRenPyCodeContainer(text, quoted))
        {
            return false;
        }

        var paired=PairedDisplayFields(text,quoted,language);
        var sourceName = Path.GetFileName(source);
        var isVisibleCollection =
            RenPyVisibleCollectionAssignmentRegex.IsMatch(text);
        var allowsUnscopedVisibleLiterals =
            text.IndexOfAny(['\r', '\n']) < 0 || isVisibleCollection;
        int cursor=0, depth=0;
        for (var index = 0; index < quoted.Count; index++)
        {
            var value = quoted[index];
            if (phoneCalls != null)
            {
                while (phoneCalls.TryPeek(out var previous) && previous.End <= value.Start) phoneCalls.Dequeue();
                if (phoneCalls.TryPeek(out var current) && current.Start <= value.Start) continue;
            }
            if (displayCalls)
            {
                // Python comments can contain unmatched quotes or parentheses.
                // Avoid falling back across them with this simpler lexer.
                if (text.AsSpan(cursor,value.Start-cursor).Contains('#')) break;
                RenPySourceReader.AdvanceDisplayScope(text,ref cursor,value.Start,ref depth);
                cursor=value.End;
                if (depth>0) continue;
            }
            if (IsTripleQuoted(text, value)
                || HasUnsupportedPythonStringPrefix(text, value.Start))
            {
                continue;
            }

            // Loose RPYC strings may contain prose. Two contractions
            // ("I'm ... you're") are not delimiters of a UI literal.
            if (IsWordApostrophe(text, value.Start) && IsWordApostrophe(text, value.End - 1))
                continue;
            if (index == 0 && RenPyPlaybackClip.IsMatch(value.Text)
                && Regex.IsMatch(text, @"\A\s*play[ \t]+(?:sound|music|overlay_audio)[ \t]+", RegexOptions.CultureInvariant))
                continue;

            var following = text.AsSpan(value.End).TrimStart();
            if (!following.IsEmpty && following[0] == ':')
            {
                // Dictionary keys and mapping names are control data. Their
                // corresponding values are considered separately below.
                continue;
            }

            if (IsFileTimeArgument(text,value)
                || text.AsSpan(0,value.Start).TrimEnd().EndsWith(".startswith(")
                || text.AsSpan(0,value.Start).TrimEnd().EndsWith("kit_icon(")) continue;
            var field = ReadRenPyLiteralField(text, value.Start);
            bool localized=paired!=null && paired.Contains(field);
            if (localized && !field.EndsWith("_"+language,StringComparison.OrdinalIgnoreCase)) continue;
            if (mixed)
            {
                // Marked arguments were already checked by the statement reader.
                // Keep adjacent ordinary catalog fields without adding the whole
                // program or accepting identifiers inside rejected marker calls.
                var prefix = text.AsSpan(0,value.Start).TrimEnd();
                if (field is "password" or "secret" or "token" or "api_key") continue;
                if (prefix.EndsWith("_(".AsSpan(),StringComparison.Ordinal))
                {
                    var parent = prefix[..^2].TrimEnd();
                    if (parent.IsEmpty || parent[^1] is not ('(' or ',' or '[')
                        || following.IsEmpty || following[0]!=')') continue;
                    var tail = following[1..].TrimStart();
                    if (!tail.IsEmpty && tail[0] is not (',' or ')' or ']')) continue;
                }
            }
            if (field.Length > 0 && RenPyControlLiteralFields.Contains(field))
            {
                continue;
            }

            if (field.Length == 0
                && (!allowsUnscopedVisibleLiterals
                    || IsRenPyMappingKeyLiteral(text, value)))
            {
                continue;
            }

            var normalized = NormalizeText(value.Text);
            if (!localized && BareIdentifierRegex.IsMatch(normalized)
                && ((field.Length == 0 && !isVisibleCollection)
                    || (field.Length > 0
                        && !RenPyVisibleLiteralFields.Contains(field))))
            {
                continue;
            }

            AddCandidate(
                entries,
                "ui",
                normalized,
                $"compiled-literal:{sourceName}:{field}",
                source,
                $"pickle@0x{offset:X}/literal:{index + 1}");
        }

        // The container itself is Python/SL2 source or an expression and can
        // never be displayed as one string. Suppress it even when every inner
        // literal was a control value.
        return true;
    }

    // Some bonus screens register display strings as sibling keyword
    // arguments. Match a single flat call only, ignoring parentheses in prose.
    // No cross-call matching, no inference from an isolated suffix.
    private static HashSet<string>? PairedDisplayFields(string text,IReadOnlyList<QuotedText> quoted,string? language)
    {
        if (language is not ("en" or "ja") || quoted.Count is <2 or >128 || text.Length>16384
            || !text.Contains("_"+language,StringComparison.OrdinalIgnoreCase)) return null;
        var fields=new Dictionary<string,List<string>>(StringComparer.OrdinalIgnoreCase);
        int end=0;
        for (int i=0;i<quoted.Count;i++)
        {
            var q=quoted[i];
            var gap=text.AsSpan(end,q.Start-end);
            if (i==0)
            {
                int start=gap.IndexOf('(');
                if (start<=0 || !BareIdentifierRegex.IsMatch(gap[..start].Trim().ToString())) return null;
                gap=gap[(start+1)..];
            }
            if (gap.IndexOfAny("()[]{}#;")>=0) return null;
            end=q.End;
            if (!gap.TrimEnd().EndsWith("=") || string.IsNullOrWhiteSpace(q.Text)) continue;
            var field=ReadRenPyLiteralField(text,q.Start);
            int split=field.LastIndexOf('_');
            if (split<=0 || field[(split+1)..] is not ("en" or "pt" or "ja" or "fr" or "es" or "it" or "ru" or "de")) continue;
            var stem=field[..split];
            if (!IsRenPyVisibleField(stem) && stem is not ("titulo" or "resumo" or "texto" or "descricao")) continue;
            if (!fields.TryGetValue(stem,out var siblings)) fields.Add(stem,siblings=[]);
            siblings.Add(field);
        }
        var tail=text.AsSpan(end).TrimEnd();
        if (!tail.EndsWith(")") || tail[..^1].IndexOfAny("()[]{}#;")>=0) return null;
        return fields.Where(p=>p.Value.Count>1 && p.Value.Contains(p.Key+"_"+language)
            && p.Value.Distinct().Count()==p.Value.Count).SelectMany(p=>p.Value).ToHashSet(StringComparer.Ordinal);
    }

    private static bool IsRenPyMappingKeyLiteral(string text, QuotedText value)
    {
        var lineStart = text.LastIndexOf('\n', Math.Max(0, value.Start - 1));
        lineStart = lineStart < 0 ? 0 : lineStart + 1;
        var lineEnd = text.IndexOf('\n', value.End);
        lineEnd = lineEnd < 0 ? text.Length : lineEnd;
        var line = text.AsSpan(lineStart, lineEnd - lineStart);
        var colon = line.IndexOf(':');
        if (colon < 0 || value.Start - lineStart >= colon)
        {
            return false;
        }

        var beforeColon = line[..colon].TrimStart();
        return beforeColon.StartsWith("(", StringComparison.Ordinal)
               && beforeColon.EndsWith(")", StringComparison.Ordinal);
    }

    private static bool LooksLikeRenPyCodeContainer(
        string text,
        IReadOnlyList<QuotedText> quoted)
    {
        var trimmed = text.TrimStart();
        if (RenPyCodeLineRegex.IsMatch(text)
            || RenPyCompositeAssignmentRegex.IsMatch(text))
        {
            return true;
        }

        if (trimmed.StartsWith("call screen ", StringComparison.Ordinal)
            || trimmed.StartsWith("show screen ", StringComparison.Ordinal)
            || trimmed.StartsWith("hide screen ", StringComparison.Ordinal)
            || trimmed.StartsWith("play sound ", StringComparison.Ordinal)
            || trimmed.StartsWith("play music ", StringComparison.Ordinal)
            || trimmed.StartsWith("play overlay_audio ", StringComparison.Ordinal)
            || trimmed.StartsWith("stop sound", StringComparison.Ordinal)
            || trimmed.StartsWith("stop music", StringComparison.Ordinal)
            || trimmed.StartsWith("stop overlay_audio", StringComparison.Ordinal)
            || trimmed.StartsWith("pause (", StringComparison.Ordinal)
            || trimmed.StartsWith("window hide", StringComparison.Ordinal)
            || trimmed.StartsWith("window show", StringComparison.Ordinal)
            || trimmed.StartsWith("SetVariable (", StringComparison.Ordinal))
        {
            return true;
        }

        if ((RenPyExpressionRegex.IsMatch(trimmed) && !RenPySentenceEndingRegex.IsMatch(trimmed))
            || trimmed.StartsWith("not ", StringComparison.Ordinal)
            || Regex.IsMatch(
                trimmed,
                @"^\([^()\r\n]+\)\s+(?:not\s+)?in\s+[A-Za-z_]",
                RegexOptions.CultureInvariant))
        {
            return true;
        }

        var firstTokenEnd = trimmed.IndexOfAny([' ', '\t', '+', '-', '*', '/', '%', '(']);
        if (firstTokenEnd > 0)
        {
            var firstToken = trimmed[..firstTokenEnd];
            if ((firstToken.Contains('_')
                 || string.Equals(
                     firstToken,
                     firstToken.ToUpperInvariant(),
                     StringComparison.Ordinal))
                && trimmed[firstTokenEnd..].IndexOfAny(['+', '-', '*', '/', '%']) >= 0)
            {
                return true;
            }
        }

        if (trimmed.StartsWith('[')
            && trimmed.TrimEnd().EndsWith(']')
            && (quoted.Count > 0
                || text.IndexOfAny(['\r', '\n']) >= 0
                || text.Contains("Function(", StringComparison.Ordinal)
                || text.Contains("SetVariable(", StringComparison.Ordinal)
                || text.Contains("SetDict(", StringComparison.Ordinal)
                || Regex.IsMatch(
                    text,
                    @"^\[\s*(?:\(|True\b|False\b|None\b)",
                    RegexOptions.CultureInvariant)))
        {
            return true;
        }

        if (trimmed.StartsWith('(')
            && !RenPySentenceEndingRegex.IsMatch(trimmed)
            && (text.IndexOfAny(['\r', '\n']) >= 0
                || quoted.Count > 0
                || text.Contains(',')
                || text.Contains('_')
                || text.Contains(" if ", StringComparison.Ordinal)
                || text.Contains(" else ", StringComparison.Ordinal)
                || text.IndexOfAny(['+', '-', '*', '/', '%']) >= 0))
        {
            return true;
        }

        if (trimmed.StartsWith('{')
            && (quoted.Count > 0
                || text.IndexOfAny(['\r', '\n']) >= 0
                || text.Contains(':')))
        {
            return true;
        }

        var firstParenthesis = trimmed.IndexOf('(');
        if (firstParenthesis > 0
            && trimmed[..firstParenthesis].All(character =>
                char.IsLetterOrDigit(character) || character is '_' or '.'))
        {
            return true;
        }

        if (quoted.Count == 0)
        {
            return false;
        }

        if (text.IndexOfAny(['\r', '\n']) >= 0)
        {
            return trimmed.StartsWith("def ", StringComparison.Ordinal)
                   || trimmed.StartsWith("class ", StringComparison.Ordinal)
                   || trimmed.StartsWith("for ", StringComparison.Ordinal)
                   || trimmed.StartsWith("if ", StringComparison.Ordinal)
                   || trimmed.StartsWith("while ", StringComparison.Ordinal)
                   || text.Contains('=')
                   || text.Contains('(')
                   || text.Contains('[')
                   || text.Contains('{');
        }

        if (text.Contains('='))
        {
            return true;
        }

        return false;
    }

    private static bool IsTripleQuoted(string text, QuotedText value) =>
        value.Start + 2 < text.Length
        && text[value.Start + 1] == text[value.Start]
        && text[value.Start + 2] == text[value.Start];

    private static bool HasUnsupportedPythonStringPrefix(string text, int quoteStart)
    {
        if (quoteStart == 0)
        {
            return false;
        }

        var prefix = text[quoteStart - 1];
        if (prefix is not ('b' or 'B' or 'f' or 'F' or 'r' or 'R'))
        {
            return false;
        }

        return quoteStart == 1
               || !char.IsLetterOrDigit(text[quoteStart - 2])
                  && text[quoteStart - 2] != '_';
    }

    private static string ReadRenPyLiteralField(string text, int quoteStart)
    {
        var prefix = text.AsSpan(0, quoteStart).TrimEnd();
        if (!prefix.IsEmpty && prefix[^1] is 'u' or 'U')
        {
            prefix = prefix[..^1].TrimEnd();
        }

        if (prefix.IsEmpty || prefix[^1] is not ('=' or ':'))
        {
            return string.Empty;
        }

        prefix = prefix[..^1].TrimEnd();
        if (prefix.IsEmpty)
        {
            return string.Empty;
        }

        if (prefix[^1] is '\'' or '"')
        {
            var quote = prefix[^1];
            var start = prefix[..^1].LastIndexOf(quote);
            if (start >= 0)
            {
                var key = prefix[(start + 1)..^1].ToString();
                return BareIdentifierRegex.IsMatch(key) ? key : string.Empty;
            }
        }

        var end = prefix.Length;
        var startIndex = end;
        while (startIndex > 0
               && (char.IsLetterOrDigit(prefix[startIndex - 1])
                   || prefix[startIndex - 1] == '_'))
        {
            startIndex--;
        }

        if (startIndex == end)
        {
            return string.Empty;
        }

        var field = prefix[startIndex..end].ToString();
        return BareIdentifierRegex.IsMatch(field) ? field : string.Empty;
    }

    internal static bool TryReadWholeRenPyStringLiteral(string text, out string value, bool screenDisplay = false)
    {
        value = string.Empty;
        var trimmed = text.Trim();
        var quoted = ExtractQuotedTexts(trimmed);
        if (quoted.Count != 1 || quoted[0].End != trimmed.Length)
        {
            return false;
        }

        var prefix = trimmed[..quoted[0].Start];
        // ExtractQuotedTexts applies ordinary backslash escapes, so accept
        // only plain/unicode literals here. Raw/bytes/f-string expressions
        // are left for the visible runtime path.
        if (prefix.Length > 1
            || prefix.Any(character => character is not ('u' or 'U')))
        {
            return false;
        }

        value = quoted[0].Text;
        var normalized = NormalizeText(value);
        return IsPlayerVisibleCandidate(normalized) || screenDisplay && IsStructurallyValidText(normalized) &&
            RenPySourceReader.VisibleDisplayException("ui",normalized);
    }

    private IEnumerable<(uint? Slot, byte[] Payload)> ReadRpc2Payloads(
        byte[] bytes,
        string source)
    {
        if (!bytes.AsSpan().StartsWith("RENPY RPC2"u8))
        {
            yield return (null, bytes);
            yield break;
        }

        var position = 10;
        var descriptorsRead = 0;
        while (position <= bytes.Length - 12 && descriptorsRead < 64)
        {
            var slot = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(position, 4));
            var offset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(position + 4, 4));
            var length = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(position + 8, 4));
            position += 12;
            descriptorsRead++;
            if (slot == 0)
            {
                yield break;
            }

            if (length > MaximumTextFileBytes
                || offset > bytes.Length
                || length > bytes.Length - offset)
            {
                ReportDiagnostic(
                    source,
                    "rpyc",
                    "invalid_rpc2_descriptor",
                    $"descriptor:{descriptorsRead}");
                continue;
            }

            yield return (slot, bytes.AsSpan((int)offset, (int)length).ToArray());
        }

        if (descriptorsRead >= 64)
        {
            ReportDiagnostic(source, "rpyc", "rpc2_descriptor_limit");
        }
        else if (position < bytes.Length)
        {
            ReportDiagnostic(source, "rpyc", "truncated_rpc2_descriptor");
        }
    }

    private static byte[]? ReadRpaEntry(
        Stream archive,
        IReadOnlyList<RpaChunk> chunks,
        uint key)
    {
        var output = new MemoryStream();
        foreach (var chunk in chunks)
        {
            var offset = chunk.Offset ^ key;
            var length = chunk.Length ^ key;
            if (offset < 0
                || length < 0
                || length > MaximumTextFileBytes
                || offset > archive.Length
                || length > archive.Length - offset
                || output.Length + chunk.Prefix.Length + length > MaximumTextFileBytes)
            {
                return null;
            }

            output.Write(chunk.Prefix);
            archive.Position = offset;
            var remaining = (int)length;
            var buffer = new byte[Math.Min(64 * 1024, Math.Max(1, remaining))];
            while (remaining > 0)
            {
                var read = archive.Read(buffer, 0, Math.Min(buffer.Length, remaining));
                if (read == 0)
                {
                    return null;
                }

                output.Write(buffer, 0, read);
                remaining -= read;
            }
        }

        return output.ToArray();
    }

    private static string ReadAsciiHeaderLine(Stream stream, int maximumBytes)
    {
        var bytes = new List<byte>(64);
        while (bytes.Count < maximumBytes)
        {
            var value = stream.ReadByte();
            if (value < 0)
            {
                break;
            }

            if (value == '\n')
            {
                return Encoding.ASCII.GetString(bytes.ToArray()).TrimEnd('\r');
            }

            bytes.Add((byte)value);
        }

        throw new InvalidDataException("RPA header is missing or too long.");
    }

    private static byte[] ReadZlib(Stream compressed, int maximumBytes)
    {
        using var zlib = new ZLibStream(compressed, CompressionMode.Decompress, leaveOpen: true);
        using var output = new MemoryStream();
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = zlib.Read(buffer, 0, buffer.Length);
            if (read == 0)
            {
                return output.ToArray();
            }

            if (output.Length + read > maximumBytes)
            {
                throw new InvalidDataException("Compressed Ren'Py data exceeds the scanner limit.");
            }

            output.Write(buffer, 0, read);
        }
    }

    private static string? DecodeUtf8Text(byte[] bytes)
    {
        try
        {
            return StrictUtf8.GetString(bytes).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static IEnumerable<string> ReadStringReaderLines(StringReader reader)
    {
        while (reader.ReadLine() is { } line)
        {
            yield return line;
        }
    }

    private IReadOnlyList<(int Offset, string Text, int Marked, bool Spoken)> ExtractSafePickleStrings(
        byte[] pickle,
        string source,
        string payloadNode, CancellationToken token)
    {
        var result = new List<(int Offset, string Text, int Marked, bool Spoken)>();
        var position = 0;
        while (position < pickle.Length)
        {
            if ((position & 4095) == 0) token.ThrowIfCancellationRequested();
            var opcodeOffset = position;
            var opcode = pickle[position++];
            switch (opcode)
            {
                case (byte)'X':
                    CapturePicklePayload(
                        pickle,
                        ref position,
                        ReadUInt32Length(pickle, ref position),
                        opcodeOffset,
                        result,
                        source,
                        payloadNode, token);
                    break;
                case 0x8C:
                    CapturePicklePayload(
                        pickle,
                        ref position,
                        ReadByteLength(pickle, ref position),
                        opcodeOffset,
                        result,
                        source,
                        payloadNode, token);
                    break;
                case 0x8D:
                case 0x8E:
                case 0x96:
                    CapturePicklePayload(
                        pickle,
                        ref position,
                        ReadUInt64Length(pickle, ref position),
                        opcodeOffset,
                        result,
                        source,
                        payloadNode, token);
                    break;
                case (byte)'T':
                case (byte)'B':
                    CapturePicklePayload(
                        pickle,
                        ref position,
                        ReadUInt32Length(pickle, ref position),
                        opcodeOffset,
                        result,
                        source,
                        payloadNode, token);
                    break;
                case (byte)'U':
                case (byte)'C':
                    CapturePicklePayload(
                        pickle,
                        ref position,
                        ReadByteLength(pickle, ref position),
                        opcodeOffset,
                        result,
                        source,
                        payloadNode, token);
                    break;
                case (byte)'V':
                case (byte)'S':
                    var line = ReadPickleLine(pickle, ref position);
                    var text = opcode == (byte)'S' ? TrimMatchingQuotes(line) : UnescapeQuotedText(line);
                    if (IsPlayerVisibleCandidate(NormalizeText(text)))
                    {
                        result.Add((opcodeOffset, NormalizeText(text), 0,false));
                    }

                    break;
                case (byte)'c':
                case (byte)'i':
                    _ = ReadPickleLine(pickle, ref position);
                    _ = ReadPickleLine(pickle, ref position);
                    break;
                case (byte)'F':
                case (byte)'I':
                case (byte)'L':
                case (byte)'P':
                case (byte)'g':
                case (byte)'p':
                    _ = ReadPickleLine(pickle, ref position);
                    break;
                case (byte)'G':
                case 0x95:
                    AdvancePickle(ref position, 8, pickle.Length);
                    break;
                case (byte)'J':
                case (byte)'r':
                case (byte)'j':
                case 0x84:
                    AdvancePickle(ref position, 4, pickle.Length);
                    break;
                case (byte)'M':
                case 0x83:
                    AdvancePickle(ref position, 2, pickle.Length);
                    break;
                case (byte)'K':
                case (byte)'q':
                case (byte)'h':
                case 0x80:
                case 0x82:
                    AdvancePickle(ref position, 1, pickle.Length);
                    break;
                case 0x8A:
                    AdvancePickle(ref position, ReadByteLength(pickle, ref position), pickle.Length);
                    break;
                case 0x8B:
                    AdvancePickle(ref position, ReadUInt32Length(pickle, ref position), pickle.Length);
                    break;
                default:
                    // All object-construction opcodes are treated only as
                    // zero-operand bytes. No pickle object is instantiated.
                    break;
            }
        }

        return result;
    }

    private void CapturePicklePayload(
        byte[] pickle,
        ref int position,
        long length,
        int opcodeOffset,
        ICollection<(int Offset, string Text, int Marked, bool Spoken)> result,
        string source,
        string payloadNode, CancellationToken token)
    {
        if (length < 0 || length > pickle.Length - position)
        {
            throw new InvalidDataException("Invalid pickle string length.");
        }

        if (length > MaximumCatalogTextChars)
        {
            ReportDiagnostic(
                source,
                "pickle-value",
                "oversized_pickle_value",
                $"{payloadNode}/pickle@0x{opcodeOffset:X}",
                length);
        }

        // Inspect UI markers and display calls only in bounded Unicode opcodes.
        // Never scan binary data or translate the program as a whole.
        if (pickle[opcodeOffset] is (byte)'X' or 0x8C or 0x8D &&
            length <= RenPySourceReader.MaxContainerBytes &&
            (pickle.AsSpan(position,(int)length).IndexOf("_("u8) >= 0 ||
             RenPySourceReader.HasDisplayCall(pickle.AsSpan(position,(int)length))))
        {
            int ordinal=0;
            try
            {
                var code=StrictUtf8.GetString(pickle,position,(int)length);
                bool call=RenPySourceReader.ReadMarkedContainer(code,token,
                    value=>result.Add((opcodeOffset,value,++ordinal,false)),
                    value=>result.Add((opcodeOffset,value,++ordinal,true)));
                if (call)
                {
                    // Keep sibling display fields. Never use an argument
                    // from a prompt as a fallback translation candidate.
                    if (length<=MaximumCatalogTextChars)
                        result.Add((opcodeOffset,code,-2,false));
                    position+=(int)length;
                    return;
                }
            }
            catch (DecoderFallbackException) { }
            if (ordinal>0)
            {
                if (length<=MaximumCatalogTextChars)
                    result.Add((opcodeOffset,NormalizeText(StrictUtf8.GetString(pickle,position,(int)length)),-1,false));
                position+=(int)length;
                return;
            }
        }
        if (length > MaximumCatalogTextChars)
        {
            position += checked((int)length);
            return;
        }

        try
        {
            var text = NormalizeText(StrictUtf8.GetString(pickle, position, (int)length));
            if (IsPlayerVisibleCandidate(text))
            {
                result.Add((opcodeOffset, text, 0,false));
            }
        }
        catch (DecoderFallbackException)
        {
            ReportDiagnostic(
                source,
                "pickle-value",
                "invalid_utf8",
                $"{payloadNode}/pickle@0x{opcodeOffset:X}",
                length);
        }

        position += (int)length;
    }

    private static int ReadByteLength(byte[] data, ref int position)
    {
        AdvancePickle(ref position, 1, data.Length);
        return data[position - 1];
    }

    private static long ReadUInt32Length(byte[] data, ref int position)
    {
        AdvancePickle(ref position, 4, data.Length);
        return BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(position - 4, 4));
    }

    private static long ReadUInt64Length(byte[] data, ref int position)
    {
        AdvancePickle(ref position, 8, data.Length);
        var value = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(position - 8, 8));
        return value > int.MaxValue ? -1 : (long)value;
    }

    private static string ReadPickleLine(byte[] data, ref int position)
    {
        var start = position;
        while (position < data.Length && data[position] != '\n')
        {
            position++;
        }

        if (position >= data.Length)
        {
            throw new InvalidDataException("Unterminated pickle line.");
        }

        var line = Encoding.UTF8.GetString(data, start, position - start);
        position++;
        return line;
    }

    private static void AdvancePickle(ref int position, long count, int length)
    {
        if (count < 0 || count > length - position)
        {
            throw new InvalidDataException("Truncated pickle operand.");
        }

        position += (int)count;
    }

    private void ReportDiagnostic(
        string source,
        string kind,
        string reason,
        string? node = null,
        long? sizeBytes = null)
    {
        Interlocked.Increment(ref _skippedItemCount);
        if (_diagnosticSink is null)
        {
            return;
        }

        var normalizedSource = SanitizeDiagnosticValue(source, MaximumDiagnosticSourceChars);
        var normalizedNode = string.IsNullOrWhiteSpace(node)
            ? null
            : SanitizeDiagnosticValue(node, 256);
        var key = string.Join('\u001e', normalizedSource, kind, reason, normalizedNode);
        lock (_diagnosticGate)
        {
            if (_reportedDiagnostics.Count >= MaximumReportedDiagnostics
                || !_reportedDiagnostics.Add(key))
            {
                return;
            }
        }

        try
        {
            _diagnosticSink(new CatalogScanDiagnostic(
                normalizedSource,
                kind,
                reason,
                normalizedNode,
                sizeBytes is >= 0 ? sizeBytes : null));
        }
        catch
        {
            // Diagnostics are best-effort and must never affect catalog scanning.
        }
    }

    private static bool IsRecoverableCatalogException(Exception exception) =>
        exception is IOException
            or UnauthorizedAccessException
            or InvalidDataException
            or OverflowException
            or DecoderFallbackException
            or FormatException;

    private static string ClassifyCatalogFailure(Exception exception) => exception switch
    {
        UnauthorizedAccessException => "access_denied",
        DecoderFallbackException => "invalid_utf8",
        FormatException => "invalid_number",
        OverflowException => "numeric_overflow",
        InvalidDataException when string.Equals(
            exception.Message,
            "Invalid pickle string length.",
            StringComparison.Ordinal) => "invalid_pickle_string_length",
        InvalidDataException => "invalid_data",
        IOException => "io_error",
        _ => "unexpected_error",
    };

    private static string SanitizeDiagnosticValue(string? value, int maximumLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(value.Length, maximumLength));
        foreach (var character in value)
        {
            if (builder.Length >= maximumLength)
            {
                break;
            }

            builder.Append(char.IsControl(character) ? ' ' : character);
        }

        return builder.ToString().Trim();
    }

    private static IReadOnlyList<QuotedText> ExtractQuotedTexts(string line)
    {
        var result = new List<QuotedText>();
        for (var index = 0; index < line.Length; index++)
        {
            var quote = line[index];
            if (quote is not ('\'' or '"'))
            {
                continue;
            }

            var start = index;
            var triple = index + 2 < line.Length
                         && line[index + 1] == quote
                         && line[index + 2] == quote;
            index += triple ? 3 : 1;
            var contentStart = index;
            var builder = new StringBuilder();
            var escaped = false;
            for (; index < line.Length; index++)
            {
                var character = line[index];
                if (escaped)
                {
                    builder.Append('\\').Append(character);
                    escaped = false;
                    continue;
                }

                if (character == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (character == quote
                    && (!triple
                        || index + 2 < line.Length
                        && line[index + 1] == quote
                        && line[index + 2] == quote))
                {
                    var end = index + (triple ? 3 : 1);
                    result.Add(new QuotedText(start, end, UnescapeQuotedText(builder.ToString())));
                    index = end - 1;
                    break;
                }

                builder.Append(character);
            }

            _ = contentStart;
        }

        return result;
    }

    private void ScanOrdinaryTextFiles(
        string root,
        string dataDirectory,
        GameEngineKind engine,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        var rpgMakerWebRoot = engine is GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz
            ? RpgMakerWebRoot(root, dataDirectory)
            : null;
        foreach (var path in EnumerateFiles(root, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var extension = Path.GetExtension(path);
            if (!OrdinaryTextExtensions.Contains(extension)
                || engine == GameEngineKind.RenPy && IsRenPyTranslationOutput(Path.GetRelativePath(root, path))
                || engine is GameEngineKind.RpgMakerMv or GameEngineKind.RpgMakerMz
                   && extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
                || rpgMakerWebRoot is not null && (IsRpgMakerTilesetDescription(rpgMakerWebRoot, path)
                    || IsRpgMakerReadme(root, rpgMakerWebRoot, path))
                || ShouldSkipOrdinaryFile(root, path))
            {
                continue;
            }

            try
            {
                if (new FileInfo(path).Length > MaximumTextFileBytes)
                {
                    continue;
                }

                switch (extension.ToLowerInvariant())
                {
                    case ".json":
                        ScanGenericJson(root, path, entries);
                        break;
                    case ".xml":
                        ScanXml(root, path, entries);
                        break;
                    case ".csv":
                        ScanCsv(root, path, entries, cancellationToken);
                        break;
                    case ".yaml":
                    case ".yml":
                        ScanYaml(root, path, entries, cancellationToken);
                        break;
                    default:
                        ScanPlainLines(root, path, entries, cancellationToken);
                        break;
                }
            }
            catch (Exception exception) when (exception is IOException
                                              or UnauthorizedAccessException
                                              or JsonException
                                              or XmlException)
            {
            }
        }
    }

    private static void ScanGenericJson(
        string root,
        string path,
        ICollection<CatalogEntry> entries)
    {
        using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            64 * 1024,
            FileOptions.SequentialScan);
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
            MaxDepth = 256,
        });
        var source = RelativeSource(root, path);
        AddJsonStringLeaves(
            document.RootElement,
            "$",
            "text",
            $"file:{Path.GetFileName(path)}",
            source,
            entries,
            parseNestedJsonStrings: false,
            depth: 0);
    }

    private static void ScanXml(
        string root,
        string path,
        ICollection<CatalogEntry> entries)
    {
        var document = XDocument.Load(path, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace);
        var source = RelativeSource(root, path);
        foreach (var textNode in document.DescendantNodes().OfType<XText>())
        {
            var parent = textNode.Parent;
            if (parent is null)
            {
                continue;
            }

            var line = (textNode as IXmlLineInfo)?.HasLineInfo() == true
                ? ((IXmlLineInfo)textNode).LineNumber
                : 0;
            AddCandidate(
                entries,
                InferKind(parent.Name.LocalName, textNode.Value, "text"),
                textNode.Value,
                $"xml:{parent.Name.LocalName}",
                source,
                line > 0 ? $"line:{line}" : $"element:{parent.Name.LocalName}");
        }

        foreach (var attribute in document.Descendants().Attributes())
        {
            if (attribute.Name.LocalName is not ("description" or "help" or "label" or "message"
                or "name" or "text" or "title" or "tooltip" or "value"))
            {
                continue;
            }

            var lineInfo = (IXmlLineInfo)attribute;
            AddCandidate(
                entries,
                InferKind(attribute.Name.LocalName, attribute.Value, "text"),
                attribute.Value,
                $"xml-attribute:{attribute.Name.LocalName}",
                source,
                lineInfo.HasLineInfo()
                    ? $"line:{lineInfo.LineNumber}"
                    : $"attribute:{attribute.Name.LocalName}");
        }
    }

    private static void ScanCsv(
        string root,
        string path,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        var source = RelativeSource(root, path);
        var lineNumber = 0;
        foreach (var line in File.ReadLines(path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            lineNumber++;
            var column = 0;
            foreach (var value in ParseCsvLine(line))
            {
                AddCandidate(
                    entries,
                    InferKind(Path.GetFileNameWithoutExtension(path), value, "text"),
                    value,
                    $"csv:{Path.GetFileName(path)}",
                    source,
                    $"row:{lineNumber}/column:{column++}");
            }
        }
    }

    private static IEnumerable<string> ParseCsvLine(string line)
    {
        var value = new StringBuilder();
        var quoted = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (character == '"')
            {
                if (quoted && index + 1 < line.Length && line[index + 1] == '"')
                {
                    value.Append('"');
                    index++;
                }
                else
                {
                    quoted = !quoted;
                }

                continue;
            }

            if (character == ',' && !quoted)
            {
                yield return value.ToString();
                value.Clear();
            }
            else
            {
                value.Append(character);
            }
        }

        yield return value.ToString();
    }

    private static void ScanYaml(
        string root,
        string path,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        var source = RelativeSource(root, path);
        var lineNumber = 0;
        foreach (var rawLine in File.ReadLines(path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            lineNumber++;
            var line = StripLineComment(rawLine, '#').Trim();
            if (line.Length == 0 || line is "---" or "...")
            {
                continue;
            }

            var context = $"yaml:{Path.GetFileName(path)}";
            var value = line;
            var colon = FindDelimiterOutsideQuotes(line, ':');
            if (colon >= 0)
            {
                context = $"yaml:{line[..colon].Trim()}";
                value = line[(colon + 1)..].Trim();
            }
            else if (value.StartsWith("- ", StringComparison.Ordinal))
            {
                value = value[2..].Trim();
            }

            AddCandidate(
                entries,
                InferKind(context, value, "text"),
                TrimMatchingQuotes(value),
                context,
                source,
                $"line:{lineNumber}");
        }
    }

    // Loose text files can contain a story, credits or redistributable
    // licenses. Require both a distribution filename and a header in that
    // file. A phrase spoken in the game, even in a runtime miss, stays visible.
    private static void RemoveDistributionNotices(List<CatalogEntry> rows)
    {
        HashSet<string>? notices = null;
        foreach (var row in rows)
        {
            if (row?.Context?.StartsWith("file:", StringComparison.Ordinal) != true ||
                string.IsNullOrEmpty(row.Source) || row.Text == null ||
                row.Node?.StartsWith("line:", StringComparison.Ordinal) != true ||
                !int.TryParse(row.Node.AsSpan(5), out var n) || n is < 1 or > 32 ||
                !row.Source.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) continue;

            var name = Path.GetFileNameWithoutExtension(row.Source);
            if (!(name.Contains("license", StringComparison.OrdinalIgnoreCase)
                || name.Contains("licence", StringComparison.OrdinalIgnoreCase)
                || name.Contains("copyright", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("OFL", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith("-OFL", StringComparison.OrdinalIgnoreCase))) continue;
            var t = row.Text.AsSpan().Trim();
            if (t.Equals("Apache License", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("The MIT License", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("SIL OPEN FONT LICENSE", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("Permission is hereby granted, free of charge,", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("This Font Software is licensed under", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("TERMS AND CONDITIONS FOR USE, REPRODUCTION, AND DISTRIBUTION", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("Copyright (c)", StringComparison.OrdinalIgnoreCase)
                || t.StartsWith("Copyright ©", StringComparison.OrdinalIgnoreCase))
                (notices ??= new(StringComparer.Ordinal)).Add(row.Source);
        }
        if (notices != null)
            rows.RemoveAll(row => row?.Context?.StartsWith("file:", StringComparison.Ordinal) == true
                && notices.Contains(row.Source));
    }

    private void ScanPlainLines(
        string root,
        string path,
        ICollection<CatalogEntry> entries,
        CancellationToken cancellationToken)
    {
        var source = RelativeSource(root, path);
        var context = $"file:{Path.GetFileName(path)}";
        var lineNumber = 0;
        foreach (var line in File.ReadLines(path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            lineNumber++;
            // A Ren'Py lint report includes entire sections that look like
            // prose. Identify the file by its header, never by filename alone.
            if (lineNumber == 1 && DiagnosticTextPolicy.IsRenPyLintHeader(line))
            {
                OnEngineDiagnostic?.Invoke(new(line.Trim(), source, "line:1"));
                return;
            }
            AddCandidate(
                entries,
                InferKind(context, line, "text"),
                line,
                context,
                source,
                $"line:{lineNumber}");
        }
    }

    internal static bool IsRenPyVisibleField(string field) => RenPyVisibleLiteralFields.Contains(field);

    private static void AddCandidate(
        ICollection<CatalogEntry> entries,
        string kind,
        string? text,
        string context,
        string source,
        string node,
        bool rpgMakerEvent = false, int storyChapter = 0, int storySequence = 0, bool renPyDisplay = false, int choiceMenu = 0, int choiceFlow = 0)
    {
        var normalized = NormalizeText(text);
        if (RenPyCompiledMetadata.IsColorLiteral(kind, normalized)
            && (renPyDisplay || context.StartsWith("compiled-literal:", StringComparison.Ordinal)
                && !IsRenPyVisibleField(context[(context.LastIndexOf(':') + 1)..]))) return;
        // The engine displays the prose after indexed control codes. Retain
        // each code verbatim in the catalog key and in the translation request.
        var checkedText = rpgMakerEvent ? RpgMakerTextSyntax.MessageValidationText(kind, context, normalized) : normalized;
        if ((rpgMakerEvent && !IsStructurallyValidText(checkedText))
            || !IsPlayerVisibleCandidate(rpgMakerEvent ? RpgMakerTextSyntax.EventVisibilityText(kind, context, checkedText) : checkedText)
                // Only established attribute tables admit abbreviations
                // such as M.Defense and M.Evade, never arbitrary identifiers.
                && !(kind == "ui" && (string.Equals(context,"System:terms",StringComparison.OrdinalIgnoreCase)
                    && node.StartsWith("$.terms.params[",StringComparison.Ordinal)
                    || rpgMakerEvent && context == "plugin:ItemDescription"
                    || rpgMakerEvent && context.Equals("plugin:TMSoloMenu", StringComparison.OrdinalIgnoreCase)
                        && node.EndsWith(".name", StringComparison.Ordinal) && normalized is "M.Attack" or "M.Defense")
                    && Regex.IsMatch(normalized,@"\A[A-Z]\.[A-Z][a-z]{1,16}\z",RegexOptions.CultureInvariant)
                    && !TechnicalFileExtensions.Contains(Path.GetExtension(normalized)))
                && !(choiceMenu>0 && kind=="menu" && RenPyTextProtector.DisplayControlOnly(normalized))
                && !(renPyDisplay && IsStructurallyValidText(normalized) && RenPySourceReader.VisibleDisplayException(kind,normalized))
                && !(kind=="name" && context=="character-display" && RenPySourceReader.IsDisplayNameException(normalized)))
        {
            return;
        }

        entries.Add(new CatalogEntry(
            SanitizeKind(kind),
            normalized,
            SanitizeProvenance(context),
            source.Replace('\\', '/'),
            SanitizeProvenance(node)) { StoryChapter = storyChapter, StorySequence = storySequence, ChoiceMenu = choiceMenu, ChoiceFlow = choiceFlow });
    }

    private static int CompareCatalogProvenance(CatalogEntry left, CatalogEntry right)
    {
        var priority = RuntimePriorityRank(left).CompareTo(RuntimePriorityRank(right));
        if (priority != 0)
        {
            return priority;
        }

        var source = StringComparer.OrdinalIgnoreCase.Compare(left.Source, right.Source);
        return source != 0 ? source : StringComparer.Ordinal.Compare(left.Node, right.Node);
    }

    private static int RuntimePriorityRank(CatalogEntry entry) =>
        entry.Source?.EndsWith(
            "LiveTranslatorData/runtime-misses.tsv",
            StringComparison.OrdinalIgnoreCase) == true
            ? 0
            : 1;

    private static string InferKind(string hint, string text, string fallback)
    {
        var lower = hint.ToLowerInvariant();
        if (ContainsAny(lower, "choice", "confirm", "menu", "option", "prompt", "textbutton"))
        {
            return "menu";
        }

        if (ContainsAny(lower, "dialog", "message", "say", "speech", "story", "talk"))
        {
            return "dialogue";
        }

        if (lower == "name"
            || lower.EndsWith(":name", StringComparison.Ordinal)
            || lower.EndsWith(".name", StringComparison.Ordinal)
            || ContainsAny(lower, "character", "enemyname", "nickname", "speaker"))
        {
            return "name";
        }

        if (ContainsAny(lower, "tooltip", "description", "profile", "help"))
        {
            return "description";
        }

        if (lower.Contains("quest", StringComparison.Ordinal))
        {
            return "quest";
        }

        if (ContainsAny(lower, "armor", "attribute", "class", "equipment", "item", "skill", "stat", "status", "weapon"))
        {
            return "attribute";
        }

        if (ContainsAny(lower, "combat", "damage", "notification", "popup", "toast"))
        {
            return "notification";
        }

        if (ContainsAny(lower, "button", "currency", "label", "screen", "settings", "title", "ui"))
        {
            return "ui";
        }

        return !string.IsNullOrWhiteSpace(text)
               && text.Length <= 32
               && !text.Any(char.IsWhiteSpace)
            ? "ui"
            : SanitizeKind(fallback);
    }

    private static bool ContainsAny(string value, params string[] needles) =>
        needles.Any(needle => value.Contains(needle, StringComparison.Ordinal));

    internal static bool IsPlayerVisibleCandidate(string text)
    {
        if (!IsStructurallyValidText(text)
            || GuidRegex.IsMatch(text)
            || Base64BlobRegex.IsMatch(text))
        {
            return false;
        }

        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("ProjectSettings/", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Version=", StringComparison.Ordinal)
               && text.Contains("Culture=", StringComparison.Ordinal))
        {
            return false;
        }

        if (text.StartsWith("--", StringComparison.Ordinal)
            || DiagnosticPrefixRegex.IsMatch(text))
        {
            return false;
        }

        if (!text.Any(char.IsWhiteSpace))
        {
            var visibleRichText = text.StartsWith("<", StringComparison.Ordinal)
                                  && text.EndsWith(">", StringComparison.Ordinal)
                                  && HasVisibleTextOutsideRichTextTags(text);
            if (!visibleRichText
                && (QualifiedIdentifierRegex.IsMatch(text)
                    || text.Contains("::", StringComparison.Ordinal)
                    || text.Contains('/')
                    || text.Contains('\\')
                    || UnityInternalUiIdentifierRegex.IsMatch(text)
                    || text.StartsWith("m_", StringComparison.Ordinal)
                    || text.StartsWith("<", StringComparison.Ordinal)
                       && text.EndsWith(">", StringComparison.Ordinal)))
            {
                return false;
            }

            var extension = Path.GetExtension(text);
            if (extension.Length > 0 && TechnicalFileExtensions.Contains(extension))
            {
                return false;
            }
        }

        var symbols = text.Count(character =>
            !char.IsLetterOrDigit(character)
            && !char.IsWhiteSpace(character)
            && !char.IsPunctuation(character));
        return symbols <= Math.Max(16, text.Length / 2);
    }

    internal static bool HasVisibleTextOutsideRichTextTags(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        var index = 0;
        while (index < text.Length)
        {
            if (text[index] == '<')
            {
                var end = text.IndexOf('>', index + 1);
                if (end < 0)
                {
                    return true;
                }

                index = end + 1;
                continue;
            }

            if (char.IsLetterOrDigit(text[index]))
            {
                return true;
            }

            index++;
        }

        return false;
    }

    private static bool IsStructurallyValidText(string text)
    {
        if (text.Length is 0 or > MaximumCatalogTextChars) return false;
        bool foundLetter = false;
        foreach (char ch in text)
        {
            if (ch == '\uFFFD' || char.IsControl(ch) && ch is not ('\n' or '\t')) return false;
            if (!foundLetter && char.IsLetter(ch)) foundLetter = true;
        }
        return foundLetter;
    }

    private static bool IsUnityPlaceholder(string text) =>
        text is "New Text" or "Lorem Ipsum" or "wibble";

    private static string NormalizeText(string? text)
    {
        return string.IsNullOrEmpty(text)
            ? string.Empty
            : text.Replace("\r\n", "\n", StringComparison.Ordinal)
                .Replace('\r', '\n')
                .Trim();
    }

    private static string SanitizeKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return "text";
        }

        if (kind is "menu" or "ui" or "dialogue" or "name" or "script" or "description" or "text") return kind;
        var builder = new StringBuilder(Math.Min(kind.Length, 64));
        foreach (var character in kind.Trim().ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.')
            {
                builder.Append(character);
                if (builder.Length == 64)
                {
                    break;
                }
            }
        }

        return builder.Length == 0 ? "text" : builder.ToString();
    }

    private static string SanitizeProvenance(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var normalized = NormalizeText(value)
            .Replace('\t', ' ')
            .Replace('\n', ' ');
        if (normalized.Length <= 512 && !normalized.AsSpan().ContainsAnyInRange('\0','\u001f')
            && !normalized.AsSpan().ContainsAnyInRange('\u007f','\u009f')) return normalized;
        var builder = new StringBuilder(Math.Min(normalized.Length, 512));
        foreach (var character in normalized)
        {
            if (!char.IsControl(character))
            {
                builder.Append(character);
                if (builder.Length == 512)
                {
                    break;
                }
            }
        }

        return builder.ToString();
    }

    private static string NormalizeRuntimeIdentity(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Trim();
        if (normalized.Length > 4096
            || normalized.Any(character => char.IsControl(character)))
        {
            return string.Empty;
        }

        return normalized;
    }

    private static string SanitizeSource(string? value)
    {
        var source = SanitizeProvenance(value).Replace('\\', '/');
        return source.Length == 0 ? "unknown" : source;
    }

    private static string RelativeSource(string root, string path)
    {
        try
        {
            return Path.GetRelativePath(root, path).Replace('\\', '/');
        }
        catch (ArgumentException)
        {
            return Path.GetFileName(path);
        }
    }

    internal static IEnumerable<string> EnumerateFiles(
        string root,
        CancellationToken cancellationToken)
    {
        if (!Directory.Exists(root))
        {
            yield break;
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            ReturnSpecialDirectories = false,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System,
        };
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(root, "*", options);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var path in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(root, path);
            if (relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .SkipLast(1)
                .Any(IsIgnoredDirectorySegment))
            {
                continue;
            }

            yield return path;
        }
    }

    private static bool IsIgnoredDirectorySegment(string segment) =>
        IgnoredDirectoryNames.Contains(segment)
        || segment.EndsWith(
            "_BurstDebugInformation_DoNotShip",
            StringComparison.OrdinalIgnoreCase);

    private static bool ShouldSkipOrdinaryFile(string root, string path)
    {
        if (IgnoredOrdinaryFileNames.Contains(Path.GetFileName(path)))
        {
            return true;
        }

        var segments = Path.GetRelativePath(root, path)
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return segments.Any(segment =>
            segment.Equals("Managed", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("BepInEx", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
            || segment.Equals("js", StringComparison.OrdinalIgnoreCase)
               && segments.Any(other => other.Equals("libs", StringComparison.OrdinalIgnoreCase)));
    }

    private static string JsonPropertyPath(string parent, string property)
    {
        return property.All(character => char.IsLetterOrDigit(character) || character is '_' or '-')
            ? $"{parent}.{property}"
            : $"{parent}['{property.Replace("'", "\\'", StringComparison.Ordinal)}']";
    }



    private static string StripLineComment(string line, char comment)
    {
        var quote = '\0';
        var escaped = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (character == '\\')
            {
                escaped = true;
                continue;
            }

            if (quote == '\0' && character is '\'' or '"')
            {
                quote = character;
            }
            else if (quote != '\0' && character == quote)
            {
                quote = '\0';
            }
            else if (quote == '\0' && character == comment)
            {
                return line[..index];
            }
        }

        return line;
    }

    private static int FindDelimiterOutsideQuotes(string line, char delimiter)
    {
        var quote = '\0';
        var escaped = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (character == '\\')
            {
                escaped = true;
            }
            else if (quote == '\0' && character is '\'' or '"')
            {
                quote = character;
            }
            else if (quote != '\0' && character == quote)
            {
                quote = '\0';
            }
            else if (quote == '\0' && character == delimiter)
            {
                return index;
            }
        }

        return -1;
    }

    private static string TrimMatchingQuotes(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length >= 2
               && trimmed[0] == trimmed[^1]
               && trimmed[0] is '\'' or '"'
            ? UnescapeQuotedText(trimmed[1..^1])
            : trimmed;
    }

    private static string UnescapeQuotedText(string value)
    {
        var builder = new StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            var character = value[index];
            if (character != '\\' || index + 1 >= value.Length)
            {
                builder.Append(character);
                continue;
            }

            var escaped = value[++index];
            builder.Append(escaped switch
            {
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                '\\' => '\\',
                '\'' => '\'',
                '"' => '"',
                _ => '\\',
            });
            if (escaped is not ('n' or 'r' or 't' or '\\' or '\'' or '"'))
            {
                builder.Append(escaped);
            }
        }

        return builder.ToString();
    }

    private readonly record struct RpaChunk(long Offset, long Length, byte[] Prefix);

    /// <summary>
    /// Reads only the primitive container subset used by RPA2/3 indexes. It
    /// deliberately rejects every pickle opcode capable of resolving a global,
    /// invoking a callable or constructing an application object.
    /// </summary>
    private sealed class SafePickleIndexReader
    {
        private static readonly object Mark = new();

        private readonly byte[] _data;
        private readonly List<object?> _stack = [];
        private readonly Dictionary<int, object?> _memo = [];
        private int _position;
        private int _nextMemoIndex;

        public SafePickleIndexReader(byte[] data)
        {
            _data = data;
        }

        public IReadOnlyDictionary<string, IReadOnlyList<RpaChunk>> ReadIndex(bool strict = false)
        {
            var root = ReadPrimitiveGraph();
            if (root is not Dictionary<string, object?> dictionary)
            {
                throw new InvalidDataException("RPA index root is not a dictionary.");
            }

            var result = new Dictionary<string, IReadOnlyList<RpaChunk>>(StringComparer.Ordinal);
            foreach (var pair in dictionary)
            {
                var name = pair.Key.Replace('\\', '/');
                // Some archives include anonymous metadata under an empty key.
                // It cannot identify any script, language or font path this
                // translator reads. The full primitive graph was already
                // validated above, including forbidden executable opcodes.
                if (name.Length == 0) continue;
                if (name.Length > 4096
                    || Path.IsPathRooted(name)
                    || name.Split('/').Any(segment => segment == "..")
                    || name.Any(char.IsControl))
                {
                    if (strict) throw new InvalidDataException("RPA source layer index contains an unsafe path.");
                    continue;
                }

                var tuples = EnumerateTuples(pair.Value);
                var chunks = new List<RpaChunk>();
                foreach (var tuple in tuples)
                {
                    if (tuple.Count < 2
                        || !TryInteger(tuple[0], out var offset)
                        || !TryInteger(tuple[1], out var length))
                    {
                        if (strict) throw new InvalidDataException("RPA source layer index contains an invalid entry.");
                        continue;
                    }

                    var prefix = tuple.Count >= 3
                        ? tuple[2] switch
                        {
                            byte[] bytes => bytes,
                            string text => Encoding.UTF8.GetBytes(text),
                            null => [],
                            _ => [],
                        }
                        : [];
                    if (prefix.Length > 1024 * 1024)
                    {
                        if (strict) throw new InvalidDataException("RPA source layer index contains an oversized prefix.");
                        continue;
                    }

                    chunks.Add(new RpaChunk(offset, length, prefix));
                }

                if (chunks.Count > 0)
                {
                    result[name] = chunks;
                }
            }

            return result;
        }

        private object? ReadPrimitiveGraph()
        {
            while (_position < _data.Length)
            {
                var opcode = ReadByte();
                switch (opcode)
                {
                    case 0x80: // PROTO
                        _ = ReadByte();
                        break;
                    case 0x95: // FRAME
                        _ = ReadUInt64();
                        break;
                    case (byte)'.': // STOP
                        return Pop();
                    case (byte)'(': // MARK
                        Push(Mark);
                        break;
                    case (byte)'}': // EMPTY_DICT
                        Push(new Dictionary<string, object?>(StringComparer.Ordinal));
                        break;
                    case (byte)']': // EMPTY_LIST
                    case (byte)')': // EMPTY_TUPLE
                        Push(new List<object?>());
                        break;
                    case (byte)'X': // BINUNICODE
                        Push(ReadUtf8(ReadUInt32Length()));
                        break;
                    case 0x8C: // SHORT_BINUNICODE
                        Push(ReadUtf8(ReadByte()));
                        break;
                    case 0x8D: // BINUNICODE8
                        Push(ReadUtf8(ReadBoundedLength(ReadUInt64())));
                        break;
                    case (byte)'V': // UNICODE
                        Push(UnescapeQuotedText(ReadLine()));
                        break;
                    case (byte)'T': // BINSTRING
                    case (byte)'B': // BINBYTES
                        Push(ReadBytes(ReadUInt32Length()));
                        break;
                    case (byte)'U': // SHORT_BINSTRING
                    case (byte)'C': // SHORT_BINBYTES
                        Push(ReadBytes(ReadByte()));
                        break;
                    case 0x8E: // BINBYTES8
                    case 0x96: // BYTEARRAY8
                        Push(ReadBytes(ReadBoundedLength(ReadUInt64())));
                        break;
                    case (byte)'S': // STRING
                        Push(Encoding.UTF8.GetBytes(TrimMatchingQuotes(ReadLine())));
                        break;
                    case (byte)'N':
                        Push(null);
                        break;
                    case 0x88:
                        Push(true);
                        break;
                    case 0x89:
                        Push(false);
                        break;
                    case (byte)'J':
                        Push((long)ReadInt32());
                        break;
                    case (byte)'K':
                        Push((long)ReadByte());
                        break;
                    case (byte)'M':
                        Push((long)ReadUInt16());
                        break;
                    case 0x8A: // LONG1
                        Push(ReadLong(ReadByte()));
                        break;
                    case 0x8B: // LONG4
                        Push(ReadLong(ReadUInt32Length()));
                        break;
                    case (byte)'I':
                    case (byte)'L':
                        Push(ParseTextInteger(ReadLine()));
                        break;
                    case (byte)'G':
                        Push(BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(ReadSpan(8))));
                        break;
                    case (byte)'F':
                        _ = double.TryParse(ReadLine(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number);
                        Push(number);
                        break;
                    case (byte)'t':
                        Push(TakeAfterMark());
                        break;
                    case 0x85:
                        Push(new List<object?> { Pop() });
                        break;
                    case 0x86:
                        Push(PopTuple(2));
                        break;
                    case 0x87:
                        Push(PopTuple(3));
                        break;
                    case (byte)'l':
                        Push(TakeAfterMark());
                        break;
                    case (byte)'d':
                        Push(ToDictionary(TakeAfterMark()));
                        break;
                    case (byte)'a':
                        AppendOne();
                        break;
                    case (byte)'e':
                        AppendMany();
                        break;
                    case (byte)'s':
                        SetOne();
                        break;
                    case (byte)'u':
                        SetMany();
                        break;
                    case (byte)'q':
                        StoreMemo(ReadByte());
                        break;
                    case (byte)'r':
                        StoreMemo(checked((int)ReadUInt32()));
                        break;
                    case (byte)'p':
                        StoreMemo(ParseMemoIndex(ReadLine()));
                        break;
                    case (byte)'h':
                        LoadMemo(ReadByte());
                        break;
                    case (byte)'j':
                        LoadMemo(checked((int)ReadUInt32()));
                        break;
                    case (byte)'g':
                        LoadMemo(ParseMemoIndex(ReadLine()));
                        break;
                    case 0x94: // MEMOIZE
                        StoreMemo(_nextMemoIndex);
                        break;
                    case (byte)'0': // POP
                        _ = Pop();
                        break;
                    case (byte)'1': // POP_MARK
                        _ = TakeAfterMark();
                        break;
                    case (byte)'2': // DUP
                        Push(Peek());
                        break;
                    case (byte)'c': // GLOBAL
                    case (byte)'i': // INST
                    case (byte)'o': // OBJ
                    case (byte)'R': // REDUCE
                    case (byte)'b': // BUILD
                    case 0x81: // NEWOBJ
                    case 0x82: // EXT1
                    case 0x83: // EXT2
                    case 0x84: // EXT4
                    case 0x92: // NEWOBJ_EX
                    case 0x93: // STACK_GLOBAL
                        throw new InvalidDataException(
                            $"Executable pickle opcode 0x{opcode:X2} is forbidden in an RPA index.");
                    default:
                        throw new InvalidDataException($"Unsupported RPA pickle opcode 0x{opcode:X2}.");
                }
            }

            throw new InvalidDataException("RPA pickle has no STOP opcode.");
        }

        private static IEnumerable<List<object?>> EnumerateTuples(object? value)
        {
            if (value is not List<object?> list)
            {
                yield break;
            }

            if (list.Count >= 2 && TryInteger(list[0], out _) && TryInteger(list[1], out _))
            {
                yield return list;
                yield break;
            }

            foreach (var item in list)
            {
                if (item is List<object?> tuple)
                {
                    yield return tuple;
                }
            }
        }

        private static bool TryInteger(object? value, out long number)
        {
            switch (value)
            {
                case long longValue:
                    number = longValue;
                    return true;
                case int intValue:
                    number = intValue;
                    return true;
                default:
                    number = 0;
                    return false;
            }
        }

        private void AppendOne()
        {
            var value = Pop();
            if (Peek() is not List<object?> list)
            {
                throw new InvalidDataException("APPEND target is not a list.");
            }

            list.Add(value);
        }

        private void AppendMany()
        {
            var values = TakeAfterMark();
            if (Peek() is not List<object?> list)
            {
                throw new InvalidDataException("APPENDS target is not a list.");
            }

            list.AddRange(values);
        }

        private void SetOne()
        {
            var value = Pop();
            var key = ReadDictionaryKey(Pop());
            if (Peek() is not Dictionary<string, object?> dictionary)
            {
                throw new InvalidDataException("SETITEM target is not a dictionary.");
            }

            dictionary[key] = value;
        }

        private void SetMany()
        {
            var values = TakeAfterMark();
            if (Peek() is not Dictionary<string, object?> dictionary || values.Count % 2 != 0)
            {
                throw new InvalidDataException("Invalid SETITEMS payload.");
            }

            for (var index = 0; index < values.Count; index += 2)
            {
                dictionary[ReadDictionaryKey(values[index])] = values[index + 1];
            }
        }

        private static Dictionary<string, object?> ToDictionary(IReadOnlyList<object?> values)
        {
            if (values.Count % 2 != 0)
            {
                throw new InvalidDataException("Invalid DICT payload.");
            }

            var result = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var index = 0; index < values.Count; index += 2)
            {
                result[ReadDictionaryKey(values[index])] = values[index + 1];
            }

            return result;
        }

        private static string ReadDictionaryKey(object? value)
        {
            return value switch
            {
                string text => text,
                byte[] bytes => StrictUtf8.GetString(bytes),
                _ => throw new InvalidDataException("RPA dictionary key is not text."),
            };
        }

        private List<object?> PopTuple(int count)
        {
            if (_stack.Count < count)
            {
                throw new InvalidDataException("Truncated tuple.");
            }

            var result = _stack.GetRange(_stack.Count - count, count);
            _stack.RemoveRange(_stack.Count - count, count);
            return result;
        }

        private List<object?> TakeAfterMark()
        {
            var mark = _stack.FindLastIndex(value => ReferenceEquals(value, Mark));
            if (mark < 0)
            {
                throw new InvalidDataException("Pickle MARK is missing.");
            }

            var result = _stack.GetRange(mark + 1, _stack.Count - mark - 1);
            _stack.RemoveRange(mark, _stack.Count - mark);
            return result;
        }

        private void StoreMemo(int index)
        {
            if (index < 0 || index > 1_000_000)
            {
                throw new InvalidDataException("Pickle memo index is out of range.");
            }

            _memo[index] = Peek();
            _nextMemoIndex = Math.Max(_nextMemoIndex, index + 1);
        }

        private void LoadMemo(int index)
        {
            if (!_memo.TryGetValue(index, out var value))
            {
                throw new InvalidDataException("Pickle memo reference is missing.");
            }

            Push(value);
        }

        private void Push(object? value)
        {
            if (_stack.Count >= 1_000_000)
            {
                throw new InvalidDataException("Pickle stack limit exceeded.");
            }

            _stack.Add(value);
        }

        private object? Pop()
        {
            var value = Peek();
            _stack.RemoveAt(_stack.Count - 1);
            return value;
        }

        private object? Peek()
        {
            return _stack.Count == 0
                ? throw new InvalidDataException("Pickle stack underflow.")
                : _stack[^1];
        }

        private long ReadLong(int length)
        {
            if (length is < 0 or > 32)
            {
                throw new InvalidDataException("Pickle integer is too large.");
            }

            var value = new BigInteger(ReadBytes(length), isUnsigned: false, isBigEndian: false);
            return checked((long)value);
        }

        private static long ParseTextInteger(string text)
        {
            text = text.TrimEnd('L');
            if (text == "00")
            {
                return 0;
            }

            if (text == "01")
            {
                return 1;
            }

            if (long.TryParse(
                    text,
                    NumberStyles.Integer,
                    CultureInfo.InvariantCulture,
                    out var value))
            {
                return value;
            }

            throw new InvalidDataException("Invalid textual pickle integer.");
        }

        private static int ParseMemoIndex(string text)
        {
            if (int.TryParse(
                    text,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var value))
            {
                return value;
            }

            throw new InvalidDataException("Invalid textual pickle memo index.");
        }

        private int ReadUInt32Length() => ReadBoundedLength(ReadUInt32());

        private static int ReadBoundedLength(ulong length)
        {
            if (length > MaximumTextFileBytes)
            {
                throw new InvalidDataException("Pickle payload exceeds the scanner limit.");
            }

            return (int)length;
        }

        private string ReadUtf8(int length) => StrictUtf8.GetString(ReadBytes(length));

        private byte[] ReadBytes(int length) => ReadSpan(length).ToArray();

        private ReadOnlySpan<byte> ReadSpan(int length)
        {
            if (length < 0 || length > _data.Length - _position)
            {
                throw new InvalidDataException("Truncated pickle operand.");
            }

            var span = _data.AsSpan(_position, length);
            _position += length;
            return span;
        }

        private byte ReadByte()
        {
            if (_position >= _data.Length)
            {
                throw new InvalidDataException("Truncated pickle opcode.");
            }

            return _data[_position++];
        }

        private ushort ReadUInt16() => BinaryPrimitives.ReadUInt16LittleEndian(ReadSpan(2));

        private uint ReadUInt32() => BinaryPrimitives.ReadUInt32LittleEndian(ReadSpan(4));

        private ulong ReadUInt64() => BinaryPrimitives.ReadUInt64LittleEndian(ReadSpan(8));

        private int ReadInt32() => BinaryPrimitives.ReadInt32LittleEndian(ReadSpan(4));

        private string ReadLine()
        {
            var start = _position;
            while (_position < _data.Length && _data[_position] != '\n')
            {
                _position++;
            }

            if (_position >= _data.Length)
            {
                throw new InvalidDataException("Unterminated pickle line.");
            }

            var line = Encoding.UTF8.GetString(_data, start, _position - start);
            _position++;
            return line;
        }
    }

    private readonly record struct QuotedText(int Start, int End, string Text);

    private sealed class CatalogDocument
    {
        public int SchemaVersion { get; set; } = CatalogSchemaVersion;

        public List<CatalogEntry> Entries { get; set; } = [];

        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyCollection<EngineDiagnostic>? EngineDiagnostics { get; set; }
    }
}
