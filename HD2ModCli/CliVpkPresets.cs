using System.Text;
using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2ModCli;

// `hd2mod vpk presets <vpk...>`：**只读诊断**，回答"这个包里到底有几套材质、每套换哪几个槽位"。
//
// 为什么要有它：L4N 生态里作者会把多套配色打进**同一个材质 VPK**，靠 mdl 的 skin family 表
// （= m_nSkin）切换。我们的转换器过去只认默认族，于是另外三套"进得包、选不到" ——
// 在报告里表现为"材质数是够的"，在游戏里表现为"只有一套颜色"。
// 这个命令把那张表摊开给人看：族数、每族换了哪些槽、来源材质在不在本次给的包里。
//
// 它**不产物、不改任何文件**，因此也可以拿来找"这个包有没有材质预设"。

internal static class CliVpkPresets
{
	internal const string Command = "vpk presets";

	internal sealed record SlotView(int Slot, string SlotMaterial, string SourceMaterial, bool Changed, bool SourceAvailable);

	internal sealed record FamilyView(
		int Index,
		string? Name,
		int SlotCount,
		int ChangedCount,
		int MissingCount,
		IReadOnlyList<SlotView> Slots);

	internal sealed record ModelView(
		string Vpk,
		string Mdl,
		int Version,
		int MaterialCount,
		int SkinRefCount,
		int FamilyCount,
		bool DefaultFamilyIsIdentity,
		bool HasPresets,
		IReadOnlyList<FamilyView> Families,
		IReadOnlyList<string> Diagnostics);

	internal sealed record ScanResult(
		IReadOnlyList<string> Vpks,
		IReadOnlyList<ModelView> Models,
		IReadOnlyList<string> Notes);

	internal static int Run(CliInvocation invocation)
	{
		var options = invocation.Options;
		var paths = invocation.Command.Skip(2)
			.Where(path => !string.IsNullOrWhiteSpace(path))
			.Select(path => Path.GetFullPath(path))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToArray();

		if (paths.Length == 0)
			throw new CliUserException("VpkRequired",
				$"用法：hd2mod {Command} <VPK 文件> [<VPK 文件> ...] [--json]");

		foreach (var path in paths)
		{
			if (!File.Exists(path))
				throw new CliUserException("VpkNotFound", $"找不到 VPK 文件：{path}");
		}

		var result = Scan(paths);

		// 一个模型都没有时不是"成功但空"：这说明给错了包（材质包本身不含 mdl）。
		if (result.Models.Count == 0)
		{
			foreach (var note in result.Notes)
				Console.Error.WriteLine(note);
			throw new CliUserException("NoModelFound",
				"这几个 VPK 里没有可解析的 .mdl，读不出材质预设。"
				+ "材质包本身不含模型 —— 请把**模型 VPK**一起指过来（同一个 Mod 的模型与材质是两个文件）。");
		}

		if (options.Json) CliOutput.WriteJson(Project(result, ok: true));
		else Console.WriteLine(Format(result));
		return 0;
	}

	private static ScanResult Scan(IReadOnlyList<string> vpkPaths)
	{
		var notes = new List<string>();
		var models = new List<ModelView>();

		// 材质名 → 它在包里的路径。**按裸名索引、先到先得**，与 SourceMaterialSource 同一口径，
		// 否则"这个包里有没有这个材质"的判断会和真正的转换不一致。
		var vmtPathByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (var path in vpkPaths)
		{
			try
			{
				using var archive = VpkArchive.Open(path);
				foreach (var entry in archive.Entries)
				{
					if (!entry.Extension.Equals("vmt", StringComparison.OrdinalIgnoreCase))
						continue;
					vmtPathByName.TryAdd(entry.FileName, entry.Path);
				}
			}
			catch (Exception exception) when (IsReadFailure(exception))
			{
				notes.Add($"⚠️ 这个包打不开，已跳过：{Path.GetFileName(path)}：{exception.Message}");
			}
		}

		foreach (var path in vpkPaths)
		{
			try
			{
				using var archive = VpkArchive.Open(path);
				foreach (var entry in archive.WithExtension("mdl"))
				{
					string stem = entry.Path[..^4];
					SourceModelDocument model;
					try
					{
						model = SourceModelReader.Read(archive.Read(entry));
					}
					catch (Exception exception) when (IsReadFailure(exception))
					{
						notes.Add($"⚠️ 跳过 {Path.GetFileName(path)} :: {stem}：{exception.Message}");
						continue;
					}

					models.Add(Describe(Path.GetFileName(path), stem, model, vmtPathByName));
				}
			}
			catch (Exception exception) when (IsReadFailure(exception))
			{
				notes.Add($"⚠️ 这个包打不开，已跳过：{Path.GetFileName(path)}：{exception.Message}");
			}
		}

		return new ScanResult(vpkPaths.Select(Path.GetFileName).ToArray()!, models, notes);
	}

	private static ModelView Describe(
		string vpkName,
		string mdl,
		SourceModelDocument model,
		IReadOnlyDictionary<string, string> vmtPathByName)
	{
		static string? PathOf(IReadOnlyDictionary<string, string> index, string name)
			=> index.TryGetValue(name, out var path) ? path : null;

		// 诊断命令不筛槽位：它要看的是"文件里写了什么"，几何用到哪些槽属于转换阶段的事。
		var presets = MaterialPresetPlan.Describe(
			model,
			usedSlots: null,
			sourcePathOf: name => PathOf(vmtPathByName, name));

		var families = new List<FamilyView>(presets.Count);
		foreach (var preset in presets)
		{
			var slots = new List<SlotView>(preset.Slots.Count);
			foreach (var slot in preset.Slots)
			{
				var available = vmtPathByName.ContainsKey(slot.SourceMaterial);
				slots.Add(new SlotView(slot.Slot, slot.SlotMaterial, slot.SourceMaterial, slot.IsChanged, available));
			}

			families.Add(new FamilyView(
				preset.Index,
				preset.Name,
				slots.Count,
				slots.Count(slot => slot.Changed),
				slots.Count(slot => slot.Changed && !slot.SourceAvailable),
				slots));
		}

		var identity = model.SkinFamilies.Count > 0
			&& model.SkinFamilies[0].Materials.Count == model.MaterialPaths.Count
			&& model.SkinFamilies[0].Materials
				.Select((name, index) => string.Equals(name, model.MaterialPaths[index], StringComparison.OrdinalIgnoreCase))
				.All(same => same);

		return new ModelView(
			vpkName,
			mdl,
			model.Version,
			model.MaterialPaths.Count,
			model.SkinRefCount,
			model.SkinFamilies.Count,
			identity,
			model.HasMaterialPresets,
			families,
			model.Diagnostics.Select(item => $"{item.Code}: {item.Message}").ToArray());
	}

	private static object Project(ScanResult result, bool ok) => new
	{
		ok,
		vpks = result.Vpks,
		// 有预设的模型排前面：这条命令就是为了找它们。
		models = result.Models
			.OrderByDescending(model => model.HasPresets)
			.ThenBy(model => model.Mdl, StringComparer.OrdinalIgnoreCase)
			.Select(model => new
			{
				vpk = model.Vpk,
				mdl = model.Mdl,
				version = model.Version,
				materials = model.MaterialCount,
				skinRefCount = model.SkinRefCount,
				families = model.FamilyCount,
				defaultFamilyIsIdentity = model.DefaultFamilyIsIdentity,
				hasPresets = model.HasPresets,
				presets = model.Families.Select(family => new
				{
					index = family.Index,
					name = family.Name,
					slots = family.SlotCount,
					changed = family.ChangedCount,
					missing = family.MissingCount,
					entries = family.Slots
						.Where(slot => slot.Changed)
						.Select(slot => new
						{
							slot = slot.Slot,
							material = slot.SlotMaterial,
							source = slot.SourceMaterial,
							sourceExists = slot.SourceAvailable,
						}),
				}),
				diagnostics = model.Diagnostics,
			}),
		notes = result.Notes,
	};

	private static string Format(ScanResult result)
	{
		const int DetailLimit = 8;
		var lines = new List<string>
		{
			$"vpk presets：{result.Vpks.Count} 个 VPK → {result.Models.Count} 个模型，"
				+ $"其中 {result.Models.Count(model => model.HasPresets)} 个有材质预设。",
			string.Empty,
		};

		foreach (var model in result.Models
			.OrderByDescending(model => model.HasPresets)
			.ThenBy(model => model.Mdl, StringComparer.OrdinalIgnoreCase))
		{
			lines.Add($"{model.Vpk}  ::  {model.Mdl}");
			lines.Add($"  材质名 {model.MaterialCount}   槽 {model.SkinRefCount}   族 {model.FamilyCount}   "
				+ $"默认族恒等：{(model.DefaultFamilyIsIdentity ? "是" : "否")}   "
				+ $"可拆预设：{(model.HasPresets ? "是" : "否")}");

			if (!model.HasPresets)
			{
				lines.Add("  （没有多套材质：只有一个默认族，或这张表与材质名对不上）");
			}
			else
			{
				foreach (var family in model.Families)
				{
					var name = string.IsNullOrWhiteSpace(family.Name) ? "（未派生）" : family.Name!;
					lines.Add($"  预设 {family.Index}  {name,-12} 换内容 {family.ChangedCount}"
						+ (family.MissingCount == 0 ? string.Empty : $"   ⚠️ 来源缺 {family.MissingCount}"));

					var changed = family.Slots.Where(slot => slot.Changed).ToArray();
					foreach (var slot in changed.Take(DetailLimit))
					{
						lines.Add($"      槽 {slot.Slot,2}  {slot.SlotMaterial,-28} ← {slot.SourceMaterial}"
							+ (slot.SourceAvailable ? string.Empty : "   （本批里找不到这个材质）"));
					}

					if (changed.Length > DetailLimit)
						lines.Add($"      …共 {changed.Length} 个槽，只列前 {DetailLimit} 个");
				}
			}

			foreach (var diagnostic in model.Diagnostics)
				lines.Add($"  ⚠️ {diagnostic}");
			lines.Add(string.Empty);
		}

		foreach (var note in result.Notes)
			lines.Add(note);

		if (result.Models.Any(model => model.HasPresets))
		{
			lines.Add("说明：一个预设 = 一个材质 patch（`m_nSkin` 一次换全部槽位）。");
			lines.Add("      预设里的材质**沿用槽位的材质名**，所以材质 id 不变 —— 换 patch 就换外观，");
			lines.Add("      Unit 与运行时都不用动。");
		}

		return string.Join(Environment.NewLine, lines);
	}

	private static bool IsReadFailure(Exception exception) => exception is IOException
		or InvalidDataException
		or NotSupportedException
		or UnauthorizedAccessException
		or ArgumentException
		or IndexOutOfRangeException
		or KeyNotFoundException;
}
