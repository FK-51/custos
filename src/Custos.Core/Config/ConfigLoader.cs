using Custos.Core.Agents;
using Custos.Core.Util;

namespace Custos.Core.Config;

/// <summary>読み込んだ設定一式。ハッシュは結果に記録する（設計書 第12.6節、第17.4節）。</summary>
public sealed record ConfigSet(
    string Directory,
    AppConfig App,
    StateConfig State,
    AuthorityConfig Authority,
    EnvironmentConfig Environment,
    InvariantsConfig? Invariants,
    SecurityConfig? Security,
    PerformanceConfig? Performance,
    SamplingConfig? Sampling,
    AgentsConfig? Agents,
    string Hash,
    IReadOnlyDictionary<string, string> FileHashes)
{
    /// <summary>実際に使われる設定と出どころ（既定値を持つファイルと、フレームワークが作った state.yaml。設計書 第24.12節）。</summary>
    public IReadOnlyList<EffectiveFile> Effective { get; init; } = [];

    /// <summary>
    /// state.yaml の出どころ：file（検証用リポジトリ）、generated（DBのスキーマからフレームワークが作った。&lt;data&gt;/generated/state.yaml）、
    /// none（どちらもない。起動の後に作る）。設計書 第24.11節。
    /// </summary>
    public string StateOrigin { get; init; } = "file";

    /// <summary>authority.yaml があるか。なければ宣言が空の権威マップとして扱い、成熟度は「導入中」になる（設計書 第17.5節、第24.11節）。</summary>
    public bool AuthorityDeclared { get; init; } = true;
}

/// <summary>読み込みの結果。書式の誤り（A-2）と参照の誤り（A-4）を分けて持つ。</summary>
public sealed record ConfigLoadResult(
    ConfigSet? Config,
    IReadOnlyList<ConfigError> FormatErrors,
    IReadOnlyList<ConfigError> ReferenceErrors,
    IReadOnlyList<string> Warnings)
{
    /// <summary>書式も参照も正しいか。</summary>
    public bool Ok => Config != null && FormatErrors.Count == 0 && ReferenceErrors.Count == 0;

    /// <summary>誤りがあれば例外にする。</summary>
    public ConfigSet Require()
    {
        if (!Ok || Config == null)
        {
            var lines = FormatErrors.Concat(ReferenceErrors).Select(e => "  " + e);
            throw new CustosException("設定ファイルに誤りがあります:\n" + string.Join("\n", lines));
        }

        return Config;
    }
}

/// <summary>検証用リポジトリの config/ を読む。</summary>
public static class ConfigLoader
{
    /// <summary>
    /// 必須のファイル（設計書 第18.1節、第24.11節）。state.yaml はなければDBのスキーマから作り、authority.yaml はなければ宣言が空の権威マップにする。
    /// </summary>
    public static readonly IReadOnlyList<string> RequiredFiles = ["app.yaml", "environment.yaml"];

    /// <summary>フレームワークが作った state.yaml の置き場所（データの置き場所の下）。</summary>
    public static string GeneratedDir(string dataDir) => Path.Combine(dataDir, "generated");

    /// <summary>書式を定めているファイル（設計書 第18.1節）。</summary>
    public static readonly IReadOnlyList<string> KnownFiles =
    [
        "app.yaml", "state.yaml", "authority.yaml", "invariants.yaml", "security.yaml",
        "environment.yaml", "performance.yaml", "sampling.yaml", "agents.yaml",
    ];

    /// <summary>
    /// ディレクトリの設定一式を読む。generatedDir（&lt;data&gt;/generated）を渡すと、state.yaml がないときに、そこに作った state.yaml を使う。
    /// </summary>
    public static ConfigLoadResult Load(string directory, string? generatedDir = null)
    {
        var errors = new ConfigErrors();
        var warnings = new List<string>();
        var fileHashes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!System.IO.Directory.Exists(directory))
        {
            errors.Add(directory, string.Empty, "設定のディレクトリがありません");
            return new ConfigLoadResult(null, errors.Items, [], warnings);
        }

        foreach (var file in System.IO.Directory.EnumerateFiles(directory, "*.yaml"))
        {
            var name = Path.GetFileName(file);
            if (!KnownFiles.Contains(name, StringComparer.Ordinal))
            {
                errors.Add(name, string.Empty, "書式を定めていないファイルです（第18.1節の一覧にない）");
            }
        }

        YNode? Read(string name, bool required)
        {
            var path = Path.Combine(directory, name);
            if (!File.Exists(path))
            {
                if (required)
                {
                    errors.Add(name, string.Empty, "必須の設定ファイルがありません");
                }

                return null;
            }

            var text = File.ReadAllText(path);
            fileHashes[name] = Hashing.Sha256Hex(text);
            return YamlDocument.Parse(text, name, errors);
        }

        var effective = new List<EffectiveFile>();

        // 既定値を持つファイル：既定値に、ファイルに書いた項目だけを重ねる（設計書 第24.12節）
        YNode? ReadWithDefault(string name)
        {
            var defaultText = ConfigDefaults.Text(name);
            fileHashes["defaults/" + name] = Hashing.Sha256Hex(defaultText);
            var defaultRoot = YamlDocument.Parse(defaultText, name + "（既定値）", errors);
            if (defaultRoot == null)
            {
                return null;
            }

            YNode? fileRoot = null;
            if (File.Exists(Path.Combine(directory, name)))
            {
                fileRoot = Read(name, false);
                if (fileRoot == null)
                {
                    return null;
                }

                if (!fileRoot.IsMap)
                {
                    fileRoot.Error("マッピング（キー: 値）で書いてください");
                    return null;
                }
            }

            var (root, provenance) = ConfigDefaults.Merge(name, defaultRoot.Node, fileRoot?.Node);
            effective.Add(new EffectiveFile(name, fileRoot == null ? "default" : "merged", root, provenance));
            return new YNode(root, name, string.Empty, errors);
        }

        var appNode = Read("app.yaml", true);
        var stateOrigin = "file";
        var stateNode = Read("state.yaml", false);
        if (stateNode == null && !File.Exists(Path.Combine(directory, "state.yaml")))
        {
            var generated = generatedDir == null ? null : Path.Combine(generatedDir, "state.yaml");
            if (generated != null && File.Exists(generated))
            {
                var text = File.ReadAllText(generated);
                fileHashes["generated/state.yaml"] = Hashing.Sha256Hex(text);
                stateNode = YamlDocument.Parse(text, "state.yaml（DBのスキーマから作ったもの）", errors);
                stateOrigin = "generated";
            }
            else
            {
                stateOrigin = "none";
            }
        }

        var envNode = Read("environment.yaml", true);
        var authorityNode = Read("authority.yaml", false);
        var invariantsNode = Read("invariants.yaml", false);
        var securityNode = Read("security.yaml", false);
        var performanceNode = ReadWithDefault("performance.yaml");
        var samplingNode = ReadWithDefault("sampling.yaml");
        var agentsNode = ReadWithDefault("agents.yaml");

        var app = appNode == null ? null : ConfigParsers.ParseApp(appNode);
        var state = stateNode == null ? (stateOrigin == "none" ? new StateConfig(new Dictionary<string, StateKey>(StringComparer.Ordinal), DeterminismConfig.Strict) : null) : ConfigParsers.ParseState(stateNode);
        if (stateNode != null && stateOrigin == "generated")
        {
            effective.Add(new EffectiveFile("state.yaml", "generated", stateNode.Node, new Dictionary<string, string>(StringComparer.Ordinal) { [string.Empty] = "生成：" + Path.Combine(generatedDir ?? string.Empty, "state.yaml") }));
        }

        var environment = envNode == null ? null : ConfigParsers.ParseEnvironment(envNode);
        var authorityDeclared = File.Exists(Path.Combine(directory, "authority.yaml"));
        var authority = authorityNode == null ? (authorityDeclared ? null : AuthorityConfig.Empty) : ConfigParsers.ParseAuthority(authorityNode);
        var invariants = invariantsNode == null ? null : ConfigParsers.ParseInvariants(invariantsNode);
        var security = securityNode == null ? null : ConfigParsers.ParseSecurity(securityNode);
        var performance = performanceNode == null ? null : ConfigParsers.ParsePerformance(performanceNode);
        var sampling = samplingNode == null ? null : ConfigParsers.ParseSampling(samplingNode);
        var agents = agentsNode == null ? null : ConfigParsers.ParseAgents(agentsNode);

        if (app == null || state == null || environment == null || authority == null)
        {
            if (!errors.Any)
            {
                errors.Add(directory, string.Empty, "必須の設定を読めませんでした");
            }

            return new ConfigLoadResult(null, errors.Items, [], warnings);
        }

        var hash = Hashing.Combine(fileHashes);
        var config = new ConfigSet(directory, app, state, authority, environment, invariants, security, performance, sampling, agents, hash, fileHashes)
        {
            Effective = effective,
            StateOrigin = stateOrigin,
            AuthorityDeclared = authorityDeclared,
        };
        var references = CheckReferences(config, warnings);
        return new ConfigLoadResult(config, errors.Items, references, warnings);
    }

    /// <summary>
    /// 参照しているキーが実在するかを照合する（設計書 第14.8節、第17.3節 A-4）。
    /// 権威マップ、データの所有者、不変条件、決定性の宣言、フラグ、SLO、検証役の役割。
    /// </summary>
    public static IReadOnlyList<ConfigError> CheckReferences(ConfigSet config, List<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(warnings);
        var errors = new ConfigErrors();
        var keys = config.State.Keys;

        void Need(string file, string path, string key)
        {
            if (!keys.ContainsKey(key))
            {
                errors.Add(file, path, $"state.yaml にないキーを参照しています：{key}");
            }
        }

        foreach (var key in config.Authority.State.Keys)
        {
            Need("authority.yaml", $"state.{key}", key);
        }

        foreach (var entry in config.Authority.Ownership.Values)
        {
            Need("authority.yaml", $"ownership.{entry.Entity}.owner", entry.OwnerKey);
        }

        foreach (var key in config.State.Determinism.Volatile)
        {
            Need("state.yaml", "determinism.volatile", key);
        }

        foreach (var key in config.State.Determinism.Sort)
        {
            Need("state.yaml", "determinism.normalize.sort", key);
        }

        if (config.Invariants != null)
        {
            foreach (var invariant in config.Invariants.Invariants)
            {
                if (invariant.DeltaKey != null)
                {
                    Need("invariants.yaml", $"invariants.{invariant.Id}.delta.key", invariant.DeltaKey);
                }
            }
        }

        if (config.Security != null)
        {
            foreach (var key in config.Security.SecretStateKeys)
            {
                Need("security.yaml", "flags.state_keys", key);
            }
        }

        if (config.Performance != null)
        {
            foreach (var slo in config.Performance.Slo)
            {
                if (!config.Environment.ResourceProfiles.ContainsKey(slo.Profile))
                {
                    errors.Add("performance.yaml", $"slo.{slo.Id}.profile", $"environment.yaml にないプロファイルです：{slo.Profile}");
                }
            }

            foreach (var factor in config.Performance.Calibration)
            {
                foreach (var profile in (string[])[factor.From, factor.To])
                {
                    if (!config.Environment.ResourceProfiles.ContainsKey(profile))
                    {
                        errors.Add("performance.yaml", "calibration", $"environment.yaml にないプロファイルです：{profile}");
                    }
                }
            }
        }

        if (config.Sampling != null && config.Agents != null && !config.Agents.Roles.ContainsKey(config.Sampling.VerifierRole))
        {
            errors.Add("sampling.yaml", "verifier.role", $"agents.yaml にない役割です：{config.Sampling.VerifierRole}");
        }

        if (config.Agents is { } agentsConfig)
        {
            CheckAgents(config, agentsConfig, errors, warnings);
        }

        if (config.StateOrigin == "none")
        {
            warnings.Add("state.yaml がありません。custos up の後に、DBのスキーマから状態キーを作ります（<data>/generated/state.yaml。設計書 第24.11節）");
        }

        // 警告：網羅率を下げるもの（第18.3節「宣言がない場合の扱い」）
        var undeclared = keys.Keys.Where(k => !config.Authority.State.ContainsKey(k)).ToList();
        if (undeclared.Count > 0)
        {
            warnings.Add($"権威を宣言していない状態キーが {undeclared.Count} 個あります（defaults の最も厳しい扱いで検査します）：{string.Join(", ", undeclared)}");
        }

        if (!config.AuthorityDeclared)
        {
            warnings.Add("authority.yaml がありません。宣言が空の権威マップ（すべて最も厳しい扱い）で検査し、成熟度は「導入中」になります（設計書 第24.11節）");
        }
        else if (config.Authority.Ownership.Count == 0)
        {
            warnings.Add("データの所有者（ownership）の宣言がありません。権威マップの網羅率が下がります");
        }

        return errors.Items;
    }

    /// <summary>
    /// agents.yaml の制約（設計書 第18.9節）。
    /// - differ：挙げた役どうしで、エージェントとモデルの組が同じなら、on_violation に従って警告か誤りにする（モデルの省略は「既定」という同じ値）。
    /// - 役に割り当てたエージェントのモデルの API の宛先が、environment.yaml の egress_allow になければ警告する（起動しても API に届かない）。
    /// </summary>
    private static void CheckAgents(ConfigSet config, AgentsConfig agents, ConfigErrors errors, List<string> warnings)
    {
        foreach (var group in agents.Differ)
        {
            var assigned = group.Select(role => AgentSelection.Configured(agents, role)).ToList();
            var same = assigned.GroupBy(a => a.Label, StringComparer.Ordinal).Where(g => g.Count() > 1).ToList();
            foreach (var pair in same)
            {
                var message = $"differ に反しています：{string.Join(" と ", pair.Select(a => a.Role))} が同じエージェントとモデル（{pair.Key}）です";
                if (agents.OnViolation == "error")
                {
                    errors.Add("agents.yaml", "constraints", message);
                }
                else
                {
                    warnings.Add(message + "（agents.yaml の on_violation: warn）");
                }
            }
        }

        // 宛先の確認は、agents.yaml を置いて役割を割り当てたときだけ（既定値だけのときは、AI の役を使うかどうか分からない）
        if (!File.Exists(Path.Combine(config.Directory, "agents.yaml")))
        {
            return;
        }

        foreach (var agent in AgentSelection.ConfiguredAgents(agents))
        {
            if (AgentNames.ApiHost(agent) is { } host && !config.Environment.EgressAllow.Contains(host, StringComparer.OrdinalIgnoreCase))
            {
                warnings.Add($"agents.yaml で {agent} を使っていますが、environment.yaml の egress_allow に {host} がありません（出口のプロキシを通らず、モデルの API に届きません）");
            }
        }
    }
}
