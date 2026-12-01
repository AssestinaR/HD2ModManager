using HD2SourceModel;

namespace HD2SourceMigration.VpkConversion;

/// <summary>
/// 一个预设里、一个槽位的对应关系：<b>输出用哪个材质名，内容取自哪份源材质</b>。
/// <para>
/// <see cref="SlotMaterial"/> 是模型（Unit）真正引用的那个名字，<see cref="SourceMaterial"/> 是这一族
/// 在这个槽位上指定的材质。两者相同表示"这一族在这个槽位没换东西"。
/// </para>
/// </summary>
public sealed record MaterialPresetSlot(int Slot, string SlotMaterial, string SourceMaterial)
{
	/// <summary>这一族在这个槽位上换了内容（否则就是照抄默认族）。</summary>
	public bool IsChanged => !string.Equals(SlotMaterial, SourceMaterial, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 一套材质预设（= mdl 的一族 skin family）。
/// <para>
/// <b>为什么预设的单位是"一族"而不是"一个材质"。</b>Source 的 <c>m_nSkin</c> 是整具模型一个值：
/// 选了第 f 族，<b>所有</b>槽位一起换成各自那一族的材质。所以一套预设 = 一个 patch，
/// 里面装着"每个槽位一份"。
/// </para>
/// </summary>
/// <param name="Index">族下标（= <c>m_nSkin</c> 的取值）。</param>
/// <param name="Name">
/// 给人看的预设名，派生自"这一族换掉的那些材质在包里的公共目录名"（实测 <c>…/blue/…</c> → <c>blue</c>）。
/// <c>null</c> = 派生不出来（调用方退回"预设 N"）。
/// </param>
/// <param name="Slots">按槽位排列的对应关系。</param>
public sealed record MaterialPreset(int Index, string? Name, IReadOnlyList<MaterialPresetSlot> Slots)
{
	/// <summary>
	/// 这一族属于 L4N 的哪个材质分组（mdl 的 <c>neko_material_group</c>），如 <c>衣服颜色</c>。
	/// <c>null</c> = 这个包没声明分组（实测三份 L4N 包都没有）⇒ <see cref="Name"/> 只能从包内目录派生。
	/// </summary>
	public string? Group { get; init; }

	/// <summary>这一族真正要换内容的槽。空 = 这一族和默认族完全一样。</summary>
	public IEnumerable<MaterialPresetSlot> ChangedSlots => Slots.Where(slot => slot.IsChanged);
}

/// <summary>
/// 把 mdl 的 skin family 表翻译成"几套材质预设、每套怎么对应"。
/// <para>
/// <b>它是纯计算，不读文件、不碰贴图。</b>调用方给三样东西：模型文档（族表 + 材质名）、
/// 可选"几何真正用到的槽"、可选"材质名 → 包内路径"的查询。这样诊断命令与真正的转换器
/// 用的是同一套判定，不会出现"报告说有 4 套、产物只出 3 套"。
/// </para>
/// <para>
/// <b>为什么输出名固定取 <c>MaterialPaths[槽]</c>（而不是默认族那一格）。</b>
/// 那是 Unit 今天真正引用的名字 —— 材质 id 由名字派生，"名字不变"是"换 patch 就换外观、
/// Unit 与运行时都不用动"的前提。默认族恰好是恒等表时（实测三份包都是），
/// 预设 0 的产物与今天逐字节相同。
/// </para>
/// </summary>
public static class MaterialPresetPlan
{
	/// <summary>
	/// 列出这套模型的材质预设。展不开（只有一族 / 表不可信 / 没有可用槽位）时返回空。
	/// </summary>
	/// <param name="model">已解析的 mdl。</param>
	/// <param name="usedSlots">
	/// 几何真正用到的槽位。给 <c>null</c> = 全部槽位。
	/// <para>
	/// <b>生产路径必须传它。</b>实测樱羽艾玛的模型有 40 个槽、几何只用前 17 个；另外 23 个是作者
	/// 把"变体材质"当填充项列在表尾的产物。不筛掉的话，每套预设都会白背 23 个材质。
	/// </para>
	/// </param>
	/// <param name="sourcePathOf">
	/// 材质名 → 它在包里的路径（用来派生预设名，如 <c>materials/emmalimbover/blue/ekufaceBlue</c>）。
	/// <c>null</c> = 不派生名字。
	/// </param>
	public static IReadOnlyList<MaterialPreset> Describe(
		SourceModelDocument model,
		IReadOnlyCollection<int>? usedSlots = null,
		Func<string, string?>? sourcePathOf = null)
	{
		ArgumentNullException.ThrowIfNull(model);
		if (!model.HasMaterialPresets)
			return [];

		var slots = ResolveSlots(model, usedSlots);
		if (slots.Count == 0)
			return [];

		var baseline = model.SkinFamilies[0].Materials;

		// ① 每个族在**哪几个槽位**上换了东西（与默认族不同）。
		var changedByFamily = new Dictionary<int, List<int>>(model.SkinFamilies.Count);
		foreach (var family in model.SkinFamilies)
		{
			var changed = new List<int>();
			foreach (var slot in slots)
			{
				var source = slot < family.Materials.Count ? family.Materials[slot] : string.Empty;
				if (string.IsNullOrWhiteSpace(source))
					continue;
				var origin = slot < baseline.Count ? baseline[slot] : string.Empty;
				if (!string.Equals(source, origin, StringComparison.OrdinalIgnoreCase))
					changed.Add(slot);
			}

			changedByFamily[family.Index] = changed;
		}

		// ② **轴**：作者用 `neko_material_group` 声明的一条独立预设轴（衣服颜色 / 头发颜色…）。
		// 没有声明的包，所有族算同一条轴 —— 它们互相之间就是"整套配色"的候选。
		//
		// 轴是这里最关键的概念：一个变体 patch 必须覆盖**整条轴换过的槽**，而不是只有自己改的那几个。
		//   · 同轴两个选项同时启用 ⇒ 后部署那个把整条轴盖干净（不会残留前一个的半套）；
		//   · 不同轴 ⇒ 槽位天然不重叠，可以叠加（用户明确说过"不必做成互斥"）。
		// 反例（2026-11-28 的实现）：每个变体都写满全部槽位，于是"衣服1 + 头发1"里后者的
		// 衣服槽是默认值，把前者盖回去了 —— 跨轴一叠加就散架。
		var axisSlots = new Dictionary<string, SortedSet<int>>(StringComparer.OrdinalIgnoreCase);
		foreach (var family in model.SkinFamilies)
		{
			var axis = model.MaterialGroupOf(family.Index)?.Name ?? string.Empty;
			if (!axisSlots.TryGetValue(axis, out var set))
				axisSlots[axis] = set = [];
			foreach (var slot in changedByFamily[family.Index])
				set.Add(slot);
		}

		var presets = new List<MaterialPreset>(model.SkinFamilies.Count);
		var defaultFamily = model.SkinFamilies[0].Index;
		foreach (var family in model.SkinFamilies)
		{
			var group = model.MaterialGroupOf(family.Index);

			// **默认族（第 0 族）覆盖全部槽位** —— 它就是"所有东西的默认值"，
			// 也是别的选项不覆盖时唯一的兜底。它通常不属于任何轴（作者的轴从 1 族起），
			// 若也按轴过滤，基底会变成 0 个材质，整个模型就没有默认材质了。
			var coverage = family.Index == defaultFamily
				? new SortedSet<int>(slots)
				: axisSlots[group?.Name ?? string.Empty];

			var entries = new List<MaterialPresetSlot>(coverage.Count);
			foreach (var slot in coverage)
			{
				var slotMaterial = IdentityOf(model.MaterialPaths[slot]);
				if (string.IsNullOrWhiteSpace(slotMaterial))
					continue;

				var source = slot < family.Materials.Count ? family.Materials[slot] : string.Empty;
				// 这一族在这个槽位没换（或没材质）⇒ 写回默认族那一份。
				// **这不是多余**：同轴的兄弟选项可能换过这个槽，不写回就会留下别人的半套。
				if (string.IsNullOrWhiteSpace(source))
					source = slot < baseline.Count ? baseline[slot] : slotMaterial;
				if (string.IsNullOrWhiteSpace(source))
					source = slotMaterial;

				entries.Add(new MaterialPresetSlot(slot, slotMaterial, IdentityOf(source)));
			}

			// 名字优先取**作者自己写的**分组名（mdl 的 neko_material_group）——
			// 那是游戏里 L4N 菜单显示的东西，也是唯一"原作者认可"的称呼。
			// 没有分组时才退回包内目录名（实测 L4N 三份包：blue / orange / white）。
			var name = group is null
				? DeriveName(entries, sourcePathOf)
				: group.Count == 1
					? group.Name
					: $"{group.Name} {family.Index - group.FirstFamily + 1}";

			presets.Add(new MaterialPreset(family.Index, name, entries) { Group = group?.Name });
		}

		// **与默认配色一模一样的族不算"一个选项"**：实测恋星milfy 的第 9 族一个槽都没换，
		// 把它列出来只会让人以为选错了（点下去画面毫无变化）。第 0 族永远保留 —— 它是基底。
		var meaningful = presets
			.Where(preset => preset.Index == presets[0].Index || preset.ChangedSlots.Any())
			.ToList();

		return DropAmbiguousNames(meaningful.Count == 0 ? presets : meaningful);
	}

	/// <summary>
	/// 材质名的**身份形态**：与 <c>VpkPatchAssembler.StemOf</c> / <c>VmtDocument.NormalizePath</c>
	/// 完全一致（去目录、去扩展名、小写）。
	/// <para>
	/// ⚠️ <b>必须归一化，否则 unit 与材质会指向不同的 id。</b>实测 2026-12-01
	/// <c>二阶堂希罗</c>：mdl 里声明的是 <c>Body</c> / <c>SV3</c> / <c>TAC 3</c>（带大写），
	/// 而 unit 那条链用 <c>StemOf</c> 算 id（小写），预设这条链如果直接用声明名，
	/// 算出来的就是 <c>hash("Body")</c> —— 于是 unit 引用的材质在包里根本不存在，
	/// 脸上、胸口、袖口、手套全是洋红。
	/// </para>
	/// </summary>
	private static string IdentityOf(string materialName)
		=> Path.GetFileNameWithoutExtension(VmtDocument.NormalizePath(materialName));

	/// <summary>
	/// 同一个名字出现在多个预设上时，全部作废（改用"预设 N"）。
	/// <para>
	/// 实测恋星milfy：9 个变体族的材质全在同一个目录 <c>koihoshi</c> 下，派生出来全叫 <c>koihoshi</c> ——
	/// 界面上 10 行长得一模一样，等于没有名字。**名字的唯一用处就是区分它们**，区分不了就不该留。
	/// </para>
	/// </summary>
	private static IReadOnlyList<MaterialPreset> DropAmbiguousNames(List<MaterialPreset> presets)
	{
		var duplicated = presets
			.Where(preset => !string.IsNullOrWhiteSpace(preset.Name))
			.GroupBy(preset => preset.Name!, StringComparer.OrdinalIgnoreCase)
			.Where(group => group.Count() > 1)
			.Select(group => group.Key)
			.ToHashSet(StringComparer.OrdinalIgnoreCase);

		if (duplicated.Count == 0)
			return presets;

		return [.. presets.Select(preset =>
			preset.Name is not null && duplicated.Contains(preset.Name)
				? preset with { Name = null }
				: preset)];
	}

	private static IReadOnlyList<int> ResolveSlots(SourceModelDocument model, IReadOnlyCollection<int>? usedSlots)
	{
		if (usedSlots is null)
			return [.. Enumerable.Range(0, model.SkinRefCount)];

		var slots = usedSlots
			.Where(slot => slot >= 0 && slot < model.SkinRefCount)
			.Distinct()
			.Order()
			.ToArray();
		return slots;
	}

	/// <summary>
	/// 预设名 = 这一族换掉的材质在包里的**公共目录末段**。
	/// <para>
	/// 实测作者的写法就是按配色分目录：<c>materials/emmalimbover/{origin,white,blue,orange}/</c>，
	/// 于是 <c>blue</c> / <c>white</c> 天生就是给人看的名字，比"预设 2"有用得多。
	/// 换掉的材质不共一个目录、或者查不到路径时返回 <c>null</c> —— 不猜。
	/// </para>
	/// </summary>
	private static string? DeriveName(
		IReadOnlyList<MaterialPresetSlot> entries,
		Func<string, string?>? sourcePathOf)
	{
		if (sourcePathOf is null)
			return null;

		var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var entry in entries)
		{
			if (!entry.IsChanged)
				continue;

			var path = sourcePathOf(entry.SourceMaterial);
			if (string.IsNullOrWhiteSpace(path))
				return null;

			var folder = FolderOf(path);
			if (folder is null)
				return null;
			folders.Add(folder);
		}

		if (folders.Count != 1)
			return null;

		var only = folders.First();
		var slash = only.LastIndexOf('/');
		var name = slash >= 0 ? only[(slash + 1)..] : only;
		return string.IsNullOrWhiteSpace(name) ? null : name;
	}

	/// <summary>包内路径 → 目录（去掉 <c>materials/</c> 前缀与文件名）。保留大小写：名字是给人看的。</summary>
	private static string? FolderOf(string path)
	{
		var value = path.Replace('\\', '/').Trim();
		if (value.StartsWith("materials/", StringComparison.OrdinalIgnoreCase))
			value = value["materials/".Length..];

		var slash = value.LastIndexOf('/');
		return slash > 0 ? value[..slash] : null;
	}
}
