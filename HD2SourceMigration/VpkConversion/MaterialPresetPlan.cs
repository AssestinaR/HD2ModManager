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

		var presets = new List<MaterialPreset>(model.SkinFamilies.Count);
		foreach (var family in model.SkinFamilies)
		{
			var entries = new List<MaterialPresetSlot>(slots.Count);
			foreach (var slot in slots)
			{
				var slotMaterial = model.MaterialPaths[slot];
				if (string.IsNullOrWhiteSpace(slotMaterial))
					continue;

				var source = slot < family.Materials.Count ? family.Materials[slot] : string.Empty;
				// 这一族在这个槽位没有材质 ⇒ 保持默认族那一份，不凭空造一个空引用。
				if (string.IsNullOrWhiteSpace(source))
					source = slotMaterial;

				entries.Add(new MaterialPresetSlot(slot, slotMaterial, source));
			}

			// 名字优先取**作者自己写的**分组名（mdl 的 neko_material_group）——
			// 那是游戏里 L4N 菜单显示的东西，也是唯一"原作者认可"的称呼。
			// 没有分组时才退回包内目录名（实测 L4N 三份包：blue / orange / white）。
			var group = model.MaterialGroupOf(family.Index);
			var name = group is null
				? DeriveName(entries, sourcePathOf)
				: group.Count == 1
					? group.Name
					: $"{group.Name} {family.Index - group.FirstFamily + 1}";

			presets.Add(new MaterialPreset(family.Index, name, entries) { Group = group?.Name });
		}

		return DropAmbiguousNames(presets);
	}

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
