using System.Globalization;

namespace TypeWhisper.Plugin.TinyAsr;

/// <summary>One file of the model repository. Size and checksum are those of the compressed file.</summary>
internal sealed record TinyAsrFile(string Name, long Size, string Sha256);

/// <summary>A language as TypeWhisper names it and, where that differs, as the engine does.</summary>
internal sealed record TinyAsrLanguage(string Code, string? Engine = null)
{
    internal string EngineCode => Engine ?? Code;
}

/// <summary>A pack holds one small model for a few languages.</summary>
internal sealed record TinyAsrPack(string Id, TinyAsrFile File, IReadOnlyList<TinyAsrLanguage> Languages);

/// <summary>A language of a pack, chosen for a transcription.</summary>
internal sealed record TinyAsrTarget(TinyAsrPack Pack, TinyAsrLanguage Language);

/// <summary>The language packs of TinyASR and the way from a TypeWhisper language to one of them.</summary>
internal static class TinyAsrCatalog
{
    // The URLs name a commit instead of main because native code parses the files. Every file is checked against its hash.
    internal const string Revision = "0b8ad96c026b90e3d47e20fa2b3d7b0c87a68239";
    /// <summary>The revision of plugin 0.2.0 and earlier. It has the same files.</summary>
    internal const string PreviousRevision = "7a22af6ecb5b28aab96afb92be6b528b079a4d7d";
    internal const string BaseUrl = "https://huggingface.co/TelegramMessenger/TinyASR/resolve/" + Revision + "/models/";

    /// <summary>Finds speech. Every pack needs it, because the engine only hears what this model takes for speech.</summary>
    internal static readonly TinyAsrFile VoiceActivity = new("silero_vad.onnx", 1_936_861, "4f4fd094f7d05a852d037c5c190c91fd2c0b87047f4f788da63ad7322e7fbc13");
    /// <summary>Tells the spoken languages apart.</summary>
    internal static readonly TinyAsrFile LanguageDetector = new("tinylid.bin", 3_877_996, "40237963d6012b31ac8a62a3efe887f0a1a1a07ed6dd99bf0b3e48b739029876");

    /// <summary>In order of preference: of two packs with the same language the first one transcribes it.</summary>
    internal static readonly IReadOnlyList<TinyAsrPack> Packs =
    [
        new("fr-de", new("fr-de.tzf", 32_274_593, "bad824503ae2250abab9004e36e863746e540209e01200a2294314e185a6b226"),
            [new("de"), new("fr")]),
        new("en-ru-uk", new("en-ru-uk.tzf", 33_400_935, "5215d4e6c90b9c119f1267862d83833ba5b6ea9c28c5df4ebefe4265e26f2f53"),
            [new("en"), new("ru"), new("uk")]),
        new("en-es-it-pt", new("en-es-it-pt.tzf", 32_201_841, "7f2dcfcf16abd076769291aff538afa48ae08697c1ec69b90c7b9896f28b2e20"),
            [new("es"), new("it"), new("pt"), new("en")]),
        new("nl-sv-no-da-is-af", new("nl-sv-no-da-is-af.tzf", 38_278_216, "f3953e13b986071c11fc333ae6d9ca973fc0a67e9364fb5203e4ac7082e8d234"),
            [new("nl"), new("sv"), new("no", "no-Bokmål"), new("nn", "no-Nynorsk"), new("da"), new("is"), new("af")]),
        new("pl-cs-sk", new("pl-cs-sk.tzf", 31_813_763, "66ecf9a7b787e9dc77e8b1eb56357e38f309101ea8c531825b34961f8da891fd"),
            [new("pl"), new("cs"), new("sk")]),
        new("tr-az", new("tr-az.tzf", 31_313_496, "8c24de3262e4615cb0734a32be7ebf9e48eaddf60d9a9bfd4f95d16bb0691a78"),
            [new("tr"), new("az")]),
        new("el", new("el.tzf", 35_845_004, "d3f8672c1908d2bcc34c92ee33b32ea89deea0c0e94559b923d5b4a7f3cc2361"),
            [new("el")]),
        new("ro-sq", new("ro-sq.tzf", 36_809_390, "3ded1e7a2330cf38ebabbf1521d90f91ab6f3c32fbf01be009910fc190546d91"),
            [new("ro"), new("sq")]),
        new("hu-fi-et", new("hu-fi-et.tzf", 37_774_766, "1a9748a89206e1dd0d34111d36e9c26e6ce81118da9258287601adcaaebca353"),
            [new("hu"), new("fi"), new("et")]),
        new("bg-sr-hr-bs-sl-mk", new("bg-sr-hr-bs-sl-mk.tzf", 36_792_910, "5a0818f88129b4ca15a6e5684901329a056661d9b8b8025d69ac8bb242d9d189"),
            [new("bg"), new("sr"), new("sr-Latn", "sr_latn"), new("hr"), new("bs"), new("sl"), new("mk")]),
        new("lt-lv", new("lt-lv.tzf", 36_807_639, "908d833e27a77289c20ff114b9567e45836d33eb7b79af037df649906b7d6991"),
            [new("lt"), new("lv")]),
        new("be", new("be.tzf", 36_771_925, "550c75a2e67f7d9a8f9a294a30d174ea3d4e6823035ce7905581f034c406f744"),
            [new("be")]),
        new("zh", new("zh.tzf", 37_248_428, "533cd1ccf30fc6f4e0308dfa81f80f0323bacc51a927c1850a24e7a8e176bb59"),
            [new("zh", "zh-Hans"), new("zh-Hans"), new("zh-Hant")]),
        new("yue", new("yue.tzf", 39_728_127, "8e7cce5aed5c546930259bb7f0eb5073b72194c2a403775b5b30e00c32fec29e"),
            [new("yue")]),
        new("ja", new("ja.tzf", 38_764_152, "a45ae9ceefd835f445129186d305162ee40a2c7603b2c8bd762e4a51cbb303d7"),
            [new("ja")]),
        new("ko", new("ko.tzf", 37_771_646, "90628502ceb88b0d06f7d47a0d01f2a2c5be7ff5df940050c8a58837396a24f0"),
            [new("ko")]),
        new("ar", new("ar.tzf", 31_288_180, "ab77dcb6a17fd2b4b0d0ecf1534f6b1147ab28dbabcd6e5a4c4340bdd5eeb4e3"),
            [new("ar")]),
        new("he", new("he.tzf", 37_799_563, "dcda824d137c690816796803af6dfccaab82beb3a1d9387e446803b12aa2d365"),
            [new("he")]),
        new("fa", new("fa.tzf", 35_815_690, "88dce8f9af55e337f325834222808017fe5764a35e5a8ac52375b4779808e71f"),
            [new("fa")]),
        new("hi-mr-ur", new("hi-mr-ur.tzf", 31_845_582, "e3e961db0dfb0fc7508b70015280a1e7aae97d5a458840ca08b7d475e59a94ed"),
            [new("hi"), new("mr"), new("ur")]),
        new("bn", new("bn.tzf", 35_834_382, "acf676cdf33b97072f83224a5af7af105f1a4d86d7e448b6a4afc5d387cba791"),
            [new("bn")]),
        new("gu-bn-pa-si-or-as", new("gu-bn-pa-si-or-as.tzf", 38_290_793, "5199fb8981ed019731d7baa1b078043607814b9c10ee76f0ef741a4583d9c83d"),
            [new("gu"), new("pa"), new("si"), new("or"), new("as"), new("bn")]),
        new("ta-te-kn-ml", new("ta-te-kn-ml.tzf", 38_749_394, "650a602c38c3472f0edc7aed79419fa059dc1b8887dc2e49e2333503add04853"),
            [new("ta"), new("te"), new("kn"), new("ml")]),
        new("id-ms", new("id-ms.tzf", 31_307_736, "5f4dc3a9a59b4ffbac3dfcef3cbd487c1859cb3967f38c1400e7a85230ae7eac"),
            [new("id"), new("ms")]),
        new("vi", new("vi.tzf", 36_794_068, "57435cb0ccc03aabd571b15fe550dcb5474f7abc75d4e7f541aaa7d5cf6d25fe"),
            [new("vi")]),
        new("th-lo", new("th-lo.tzf", 36_804_870, "0293cfe94a3a344c308365e348570427d6436f7bcc737da961d69eedc4c2b7d8"),
            [new("th"), new("lo")]),
        new("my", new("my.tzf", 35_838_550, "d0deec7b8c745e5f66424c3b98e745d300b0c5f881372a040216dfcbdffda7ce"),
            [new("my")]),
        new("en-km", new("en-km.tzf", 30_127_841, "3c967ecf85208ef859f8610084df306b844f01a82f072aeda1413f960774d590"),
            [new("km"), new("en")]),
        new("uz", new("uz.tzf", 34_192_838, "28593eb4d94907077162a508c3953913e25ee1ae7e1c49888812e86e4a955546"),
            [new("uz", "uz-Latn"), new("uz-Latn"), new("uz-Cyrl")]),
        new("kk-ky", new("kk-ky.tzf", 37_766_858, "9af0bc3bb49824d7c5e02a9f81118b19d5d8984af75479a8ab18e8e0ccc7bd12"),
            [new("kk"), new("ky")]),
        new("tg", new("tg.tzf", 36_742_394, "362f72d70df36b7c7dfeb78b440165d2c3035468dcb39eed0997aa371ebe2f69"),
            [new("tg")]),
        new("tk", new("tk.tzf", 36_778_359, "17c8a03f92f6a80f3d20536fea81b685b8fe801f7b2226c767cf0f27fb27c967"),
            [new("tk")]),
        new("tt-ba", new("tt-ba.tzf", 37_754_681, "3417ec872ce7cd9fff0935534a01d788d05b66d5c3e1b6c84f2b46d020442052"),
            [new("tt"), new("ba")]),
        new("mn", new("mn.tzf", 36_715_471, "4ad0c074a4996f2e7de27a96504b5967fb53dc218b1c701c7c7b34d87f50f295"),
            [new("mn")]),
        new("ka-hy", new("ka-hy.tzf", 36_813_389, "28977ea8f4dae34968e1bc8f717dc8c34773fdbad97e5991c4fa369e22e5d73b"),
            [new("ka"), new("hy")]),
        new("ku", new("ku.tzf", 36_787_158, "142e1985f19571e75761fecd7d40d27d67f6c21090e4245cdebbb28205b08ae8"),
            [new("ku", "ku-Kurmanji"), new("ckb", "ku-Sorani")]),
        new("am", new("am.tzf", 36_730_123, "51a75b6df8bdc1b1d220015c5a9849499dfe63b8e1c59b7e9d4fa5777f6bb827"),
            [new("am")])
    ];

    internal static IReadOnlyList<string> LanguageCodes(IEnumerable<TinyAsrPack> packs) =>
        [.. packs.SelectMany(pack => pack.Languages).Select(language => language.Code).Distinct(StringComparer.Ordinal)];

    /// <summary>The pack and the engine's name for a code such as de, pt-BR or zh-Hant-TW, or null when no pack has the language.</summary>
    internal static TinyAsrTarget? Target(string code, IReadOnlyList<TinyAsrPack> packs)
    {
        var parts = code.Trim().Replace('_', '-').Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return null;
        var language = parts[0].ToLowerInvariant() switch { "nb" => "no", "iw" => "he", "cmn" => "zh", var other => other };
        var script = parts.Skip(1).FirstOrDefault(part => part.Length == 4)
            ?? (language == "zh" && parts.Skip(1).Any(part => part.ToUpperInvariant() is "TW" or "HK" or "MO") ? "Hant" : null);
        return (script is null ? null : Exact($"{language}-{script}")) ?? Exact(language);

        TinyAsrTarget? Exact(string wanted) => packs
            .SelectMany(pack => pack.Languages.Select(known => new TinyAsrTarget(pack, known)))
            .FirstOrDefault(target => target.Language.Code.Equals(wanted, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The languages to tell apart, each once. Without <paramref name="codes"/> all languages of the packs.</summary>
    internal static IReadOnlyList<TinyAsrTarget> Candidates(IReadOnlyList<string> codes, IReadOnlyList<TinyAsrPack> packs) =>
        [.. (codes.Count > 0 ? codes : LanguageCodes(packs)).Select(code => Target(code, packs)).OfType<TinyAsrTarget>()
            .DistinctBy(target => target.Language.Code.Split('-')[0])];

    /// <summary>The languages of a pack in words. Two scripts of one language are named once.</summary>
    internal static string Describe(TinyAsrPack pack, CultureInfo culture) =>
        string.Join(", ", pack.Languages.Where(language => !language.Code.Contains('-')).Select(language => LanguageName(language.Code, culture)));

    internal static string LanguageName(string code, CultureInfo culture)
    {
        // Windows calls both only Kurdish or not at all.
        if (code == "ku") return culture.TwoLetterISOLanguageName == "de" ? "Kurmandschi" : "Kurmanji";
        if (code == "ckb") return "Sorani";
        var before = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = culture;
            // A new instance, because the shared one keeps the name it was first asked for.
            return new CultureInfo(code).DisplayName;
        }
        catch (CultureNotFoundException) { return code; }
        finally { CultureInfo.CurrentUICulture = before; }
    }
}
