using System.IO;
using System.Text.Json;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;

namespace HD2ModCore.Infrastructure;

/// <summary>
/// <c>mods/&lt;VPK&gt;/wardrobe.json</c> 的内容：这个 VPK 模组的组件开关。
/// <para>
/// <b>为什么把"卡片是否启用"也放这里</b>：它和勾选状态是同一件事的两半——都只对这一个
/// 模组有意义。分两个文件会出现"卡片开了但勾选丢了"这种半截状态。
/// </para>
/// </summary>
public sealed record VpkWardrobeFile(
	bool ComponentTreeEnabled,
	VpkWardrobeState State,
	string? TargetArmorArchiveId = null,
	string? TargetArmorName = null,
	bool HeadMergeIntoBody = false,
	uint? TargetItemId = null,
	bool Exclusive = false,
	IReadOnlyList<VpkWardrobeTarget>? Targets = null,
	bool AutoSkipFailedTargets = false)
{
	public static VpkWardrobeFile Default { get; } = new(false, VpkWardrobeState.Empty);

	/// <summary>
	/// 专属切换的目标列表（多选，P5）。<see cref="Targets"/> 为空而有单个 <see cref="TargetItemId"/> 的旧文件读成只有一项的列表；
	/// 非专属时为空。第一项始终等于 <see cref="TargetItemId"/>（写回时单个字段保留第一项，旧版本读到的仍是合理的单目标状态）。
	/// </summary>
	public IReadOnlyList<VpkWardrobeTarget> ExclusiveTargets
		=> !Exclusive
			? []
			: Targets is { Count: > 0 }
				? Targets
				: TargetItemId is { } single ? [new VpkWardrobeTarget(single, TargetArmorName)] : [];

	/// <summary>
	/// 树的根标题：<c>VPK &lt;模组名&gt; 替换 &lt;目标护甲&gt;</c>。
	/// <para>
	/// <b>没换过目标时不加任何后缀。</b>以前会写成"（尚未指向具体护甲）"，可这个 Mod 本来就是
	/// <c>vpk2patch</c> 的产物、本来就不指向任何护甲——那句话描述的是正常状态，读起来却像缺了什么。
	/// </para>
	/// </summary>
	public string BuildTreeLabel(string modName)
		=> string.IsNullOrWhiteSpace(TargetArmorName)
			? $"VPK {modName}"
			: $"VPK {modName} 替换 {TargetArmorName}";
}

/// <summary>专属多选里记下的一个目标。</summary>
public sealed record VpkWardrobeTarget(uint ItemId, string? Name);

/// <summary>
/// VPK 模组的组件树与烘焙。
/// <para>
/// <b>为什么状态文件放在 Mod 目录而不是注册表</b>：这份开关只对<b>这一个</b> Mod 有意义，
/// 而且它描述的是"这个 patch 里哪几块几何不画"，不是"哪件护甲隐藏了什么"。放进注册表
/// 会和衣柜的护甲掩码混成一件事，切换 Mod 就会互相污染。
/// </para>
/// <para>
/// <b>为什么读 Overwrite 优先</b>：换过目标护甲之后，实际生效的是 <c>Overwrite/</c> 下那份
/// （它顶掉同名 patch）。组件树必须画"正在生效的那份"的 section，否则勾选会烘到一份
/// 根本不部署的 patch 上。
/// </para>
/// </summary>
public sealed class VpkModWardrobeService
{
	public const string StateFileName = "wardrobe.json";
	private const string Schema = "hd2mod.vpk-wardrobe/1";

	/// <summary>基础 7 槽的判据：undergarment 层 + 头盔。其余（护肩、护甲板…）不参与组件开关。</summary>
	public static bool IsBaseSlotUnit(WardrobeSectionMapUnit unit) => VpkModWardrobeTree.IsBaseSlotUnit(unit);

	public static string GetStatePath(string modDirectory)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(modDirectory);
		return Path.Combine(modDirectory, StateFileName);
	}

	/// <summary>
	/// 正在生效的 patch 目录：<c>Overwrite/</c>（若其中有 sections.json）优先，否则 <c>vpk2patch/</c>。
	/// </summary>
	public static string? ResolveEffectivePatchDirectory(string modDirectory)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(modDirectory);
		var overwrite = Path.Combine(modDirectory, ModNodePayloadLayout.OverwriteDirectoryName);
		if (File.Exists(Path.Combine(overwrite, WardrobeSectionMapFile.FileName)))
			return overwrite;
		var payload = Path.Combine(modDirectory, ModNodePayloadLayout.VpkPatchDirectoryName);
		if (File.Exists(Path.Combine(payload, WardrobeSectionMapFile.FileName)))
			return payload;
		return null;
	}

	/// <summary>
	/// 读这个 Mod 的 section 表。**优先 <c>vpk2patch/</c>（权威事实）**，其次才是生效目录。
	/// <para>
	/// <b>为什么权威在前。</b><c>vpk2patch/</c> 是"这个 VPK 翻译出来是什么"，它不随目标护甲变；
	/// <c>Overwrite/</c> 只是"当前这份变体"。组件卡片（树 + 开关）描述的是<b>这个 Mod 有什么部件</b>，
	/// 那是权威侧的事实——拿变体侧的 Unit 键去对权威侧的开关掩码，永远对不上。
	/// </para>
	/// <para>生效目录只作兜底：老版本换过甲、或转换器还没产出 <c>vpk2patch/sections.json</c> 的情况。</para>
	/// </summary>
	public static async Task<WardrobeSectionMapDocument?> ReadSectionMapAsync(string modDirectory, CancellationToken cancellationToken = default)
	{
		foreach (var directory in CandidateDirectories(modDirectory))
		{
			var path = Path.Combine(directory, WardrobeSectionMapFile.FileName);
			if (!File.Exists(path))
				continue;
			try
			{
				return await WardrobeSectionMapFile.ReadAsync(path, cancellationToken).ConfigureAwait(false);
			}
			catch (Exception exception) when (exception is IOException or InvalidDataException or JsonException)
			{
				// 坏文件不该让整张卡片消失：换下一个候选目录。
			}
		}

		return null;
	}

	/// <summary>
	/// 读这个 Mod 的组件开关表。同样**优先 <c>vpk2patch/</c>**：开关是"这个 VPK 有哪些部件"，
	/// 与目标护甲无关；<c>Overwrite/</c> 里那份是换甲时翻译出来的派生表，只在没有权威表时兜底。
	/// </summary>
	public static async Task<SectionGroupDocument?> ReadComponentsAsync(
		string modDirectory,
		CancellationToken cancellationToken = default)
	{
		foreach (var directory in CandidateDirectories(modDirectory))
		{
			var document = await SectionGroupFile.TryReadAsync(directory, cancellationToken).ConfigureAwait(false);
			if (document is not null)
				return document;
		}

		return null;
	}

	/// <summary>候选目录：权威（<c>vpk2patch/</c>）在前，生效（<c>Overwrite/</c>）在后，去重。</summary>
	private static IEnumerable<string> CandidateDirectories(string modDirectory)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(modDirectory);
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var source = Path.Combine(modDirectory, ModNodePayloadLayout.VpkPatchDirectoryName);
		if (seen.Add(source))
			yield return source;
		var effective = ResolveEffectivePatchDirectory(modDirectory);
		if (effective is not null && seen.Add(effective))
			yield return effective;
	}

	public static async Task<VpkWardrobeFile> ReadAsync(string modDirectory, CancellationToken cancellationToken = default)
	{
		var path = GetStatePath(modDirectory);
		if (!File.Exists(path)) return VpkWardrobeFile.Default;
		try
		{
			await using var stream = File.OpenRead(path);
			using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
			var root = document.RootElement;
			var enabled = root.TryGetProperty("componentTreeEnabled", out var flag) && flag.ValueKind == JsonValueKind.True;
			var targetArchiveId = root.TryGetProperty("targetArmorArchiveId", out var archive) ? archive.GetString() : null;
			var targetName = root.TryGetProperty("targetArmorName", out var armorName) ? armorName.GetString() : null;
			// 头身合并：**没有这个字段就是关着**（老状态文件一律按"不合并"读）。
			//
			// 为什么默认关：它是**产物形状**的开关，不是显示开关——打开会把头从头盔套件搬进
			// 护甲套件的胸部槽位，并且让那件头盔 item 变成空模型。这种改动必须由用户明确选择，
			// 不该因为"读到一个没有这条记录的旧文件"就替他发现一个新行为。
			var headMerge = root.TryGetProperty("headMergeIntoBody", out var headMergeElement)
				&& headMergeElement.ValueKind == JsonValueKind.True;
			var disabled = new Dictionary<string, IReadOnlyCollection<int>>(StringComparer.Ordinal);
			if (root.TryGetProperty("disabled", out var map) && map.ValueKind == JsonValueKind.Object)
			{
				foreach (var unit in map.EnumerateObject())
				{
					var indices = unit.Value.EnumerateArray()
						.Select(item => item.TryGetInt32(out var value) ? value : -1)
						.Where(value => value >= 0)
						.Order()
						.ToArray();
					if (indices.Length != 0) disabled[unit.Name] = indices;
				}
			}

			// 目标是"自己那具素体"时，显示名一律归一成「自定义素体」。
			// 老文件里存的是素体名（`水墨牛牛-…（自定义素体）`），读出来会让"目标"这一行
			// 看起来像换到了另一具素体；这个位置只该说明"目标是什么类别"。
			if (!string.IsNullOrWhiteSpace(targetArchiveId)
				&& targetArchiveId.StartsWith(RuntimeArmorRegistryService.CustomModelArchiveIdPrefix, StringComparison.OrdinalIgnoreCase))
			{
				targetName = "自定义素体";
			}

			// 专属切换（P4a）：旧文件没有这两个字段，一律按「非专属」读。
			uint? targetItemId = root.TryGetProperty("targetItemId", out var itemElement)
				&& itemElement.ValueKind == JsonValueKind.Number && itemElement.TryGetUInt32(out var itemValue)
					? itemValue
					: null;
			var exclusive = targetItemId is not null
				&& root.TryGetProperty("exclusive", out var exclusiveElement)
				&& exclusiveElement.ValueKind == JsonValueKind.True;

			// 多目标（P5）：旧文件没有 targets，读成只有 targetItemId 那一项；有则以列表为准，第一项同步回单个字段。
			var targets = new List<VpkWardrobeTarget>();
			if (exclusive && root.TryGetProperty("targets", out var targetsElement) && targetsElement.ValueKind == JsonValueKind.Array)
			{
				foreach (var item in targetsElement.EnumerateArray())
				{
					if (item.ValueKind != JsonValueKind.Object
						|| !item.TryGetProperty("itemId", out var idElement)
						|| idElement.ValueKind != JsonValueKind.Number
						|| !idElement.TryGetUInt32(out var id)
						|| targets.Any(existing => existing.ItemId == id))
						continue;
					targets.Add(new VpkWardrobeTarget(
						id,
						item.TryGetProperty("name", out var nameElement) && nameElement.ValueKind == JsonValueKind.String ? nameElement.GetString() : null));
				}
			}

			if (targets.Count == 0 && exclusive && targetItemId is { } onlyTarget)
				targets.Add(new VpkWardrobeTarget(onlyTarget, targetName));
			if (targets.Count != 0) targetItemId = targets[0].ItemId;
			var autoSkip = root.TryGetProperty("autoSkipFailedTargets", out var skipElement) && skipElement.ValueKind == JsonValueKind.True;

			return new VpkWardrobeFile(
				enabled, new VpkWardrobeState(disabled), targetArchiveId, targetName, headMerge, targetItemId, exclusive,
				targets.Count == 0 ? null : targets, autoSkip);
		}
		catch (Exception exception) when (exception is IOException or JsonException)
		{
			return VpkWardrobeFile.Default;
		}
	}

	/// <summary>
	/// 把 <c>sections.json</c> 里标了 <c>defaultDisabled</c> 的 section 作为**初值**写进 <c>wardrobe.json</c>。
	/// <para>
	/// <b>为什么需要这一步。</b>源侧的 bodygroup 有"默认关"的变体（<c>m_nBody</c> 初值 0 只画第 0 个），
	/// 我们把它们<b>也导进来了</b>（以前直接丢），所以必须让它们默认不画 —— 否则一次重建之后
	/// 过膝袜/小裙子/背心会全部同时冒出来。
	/// </para>
	/// <para>
	/// <b>只对"状态里还没有条目的 unit"生效。</b><c>Disabled</c> 是 deny 列表，"有这个 unit"就等于
	/// "用户动过它"。动过的 unit 一律不碰：那是用户的选择，重建不该覆盖。
	/// </para>
	/// </summary>
	/// <returns>写进去了就返回一句给用户看的说明；没变化/没数据返回 <c>null</c>。</returns>
	public static async Task<string?> SeedDefaultDisabledAsync(string modDirectory, CancellationToken cancellationToken = default)
	{
		var sections = await ReadSectionMapAsync(modDirectory, cancellationToken).ConfigureAwait(false);
		if (sections is null)
			return null;

		var wanted = new Dictionary<string, SortedSet<int>>(StringComparer.Ordinal);
		foreach (var unit in sections.Units)
		{
			foreach (var section in unit.Sections)
			{
				if (section.DefaultDisabled != true)
					continue;
				if (!wanted.TryGetValue(unit.FileId, out var indices))
					wanted[unit.FileId] = indices = [];
				indices.Add(section.Index);
			}
		}

		if (wanted.Count == 0)
			return null;

		var file = await ReadAsync(modDirectory, cancellationToken).ConfigureAwait(false);
		var disabled = file.State.Disabled.ToDictionary(
			pair => pair.Key,
			pair => pair.Value.ToHashSet(),
			StringComparer.Ordinal);

		var changed = new List<string>();
		foreach (var (unit, indices) in wanted)
		{
			if (disabled.ContainsKey(unit))
				continue;   // 用户动过这个 unit，交给用户
			disabled[unit] = indices.ToHashSet();
			changed.Add(unit);
		}

		if (changed.Count == 0)
			return null;

		var state = new VpkWardrobeState(disabled.ToDictionary(
			pair => pair.Key,
			pair => (IReadOnlyCollection<int>)pair.Value.Order().ToArray(),
			StringComparer.Ordinal));
		await WriteAsync(modDirectory, file with { State = state }, cancellationToken).ConfigureAwait(false);
		return $"源侧默认关闭的部件已按初值写进 wardrobe.json（{changed.Count} 个 unit）——"
			+ "它们在游戏里默认不画，要显示请在组件开关里打开。";
	}

	public static async Task WriteAsync(string modDirectory, VpkWardrobeFile file, CancellationToken cancellationToken = default)	{
		ArgumentNullException.ThrowIfNull(file);
		var path = GetStatePath(modDirectory);
		var payload = new
		{
			schema = Schema,
			componentTreeEnabled = file.ComponentTreeEnabled,
			headMergeIntoBody = file.HeadMergeIntoBody,
			targetArmorArchiveId = file.TargetArmorArchiveId,
			targetArmorName = file.TargetArmorName,
			targetItemId = file.Exclusive
				? (file.ExclusiveTargets.Count != 0 ? file.ExclusiveTargets[0].ItemId : file.TargetItemId)
				: null,
			exclusive = file.Exclusive,
			// 多目标（P5）：只有两个以上目标才写列表，单目标的文件与以前逐字相同。
			targets = file.Exclusive && file.ExclusiveTargets.Count > 1
				? file.ExclusiveTargets.Select(target => new { itemId = target.ItemId, name = target.Name }).ToArray()
				: null,
			// 「继续并记住」：这个 Mod 以后专属编译失败的目标自动跳过。只在为真时写。
			autoSkipFailedTargets = file.AutoSkipFailedTargets ? true : (bool?)null,
			disabled = file.State.Disabled.ToDictionary(
				pair => pair.Key,
				pair => pair.Value.Order().ToArray(),
				StringComparer.Ordinal),
		};
		var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
		var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		await File.WriteAllTextAsync(temporary, json, cancellationToken).ConfigureAwait(false);
		File.Move(temporary, path, overwrite: true);
	}

	/// <summary>只保留基础 7 槽的 unit，再交给 <see cref="WardrobeTree.Build"/> 画树。</summary>
	public static WardrobeTreeNode BuildTree(string label, WardrobeSectionMapDocument map)
		=> VpkModWardrobeTree.Build(label, map);

	/// <summary>
	/// 这个 Mod 是不是"VPK 版"——判据是<b>有 sections.json</b>，不是"有 vpk2patch 目录"。
	/// <para>
	/// 材质 VPK 也会产出 <c>vpk2patch/</c>，但它里面没有 Unit，换甲与组件树都无从谈起；
	/// 按目录判断会让材质包也长出一张"目标护甲"卡片，点下去只会得到"这里没有 Unit patch"。
	/// 只有含 Unit 的转换产物才会带 <c>sections.json</c>，所以用它当判据。
	/// </para>
	/// </summary>
	public static bool IsVpkMod(string modDirectory)
		=> ResolveEffectivePatchDirectory(modDirectory) is not null;

	/// <summary>
	/// 读这个 Mod <b>自己</b>登记的自定义素体 key；没有（或读不懂）返回 <c>null</c>。
	/// <para>实现放在 Core：详情页与护甲映射页都要用同一份读法（见 <see cref="VpkCustomModelFile"/>）。</para>
	/// </summary>
	public static string? TryReadOwnCustomModelKey(string modDirectory)
		=> VpkCustomModelFile.TryReadKey(modDirectory);

	/// <summary>
	/// 整个 Mod 库里被 VPK 模组"持有"的自定义素体：key → 持有它的 Mod 名。
	/// <para>
	/// <b>为什么这些素体不能手动删。</b>它们不是用户手工建的，而是某个 VPK Mod 的转换产物：
	/// 删掉它，那个 Mod 的 patch 就成了一堆没人引用的 Unit（用户看到的正是"无头 vpk2patch"），
	/// 唯一的修复办法是重新导入整个包。所以删除只该随 Mod 一起发生。
	/// </para>
	/// </summary>
	public static IReadOnlyDictionary<string, string> ReadCustomModelOwners(string modsDirectory)
		=> VpkCustomModelFile.ReadOwners(modsDirectory);
}