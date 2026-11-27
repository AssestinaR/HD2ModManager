using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using HD2GameItemAssets;
using HD2ModAdaptation.Analysis;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModCore.Application;
using HD2ModCore.Domain;
using AssetKey = HD2ModCore.Domain.AssetKey;

namespace HD2ModCore.Infrastructure;

public sealed record CustomModelConversionPlan(RuntimeArmorRegistryModel Model, CrossArmorTransferPlan Transfer);
public sealed record CustomModelConversionResult(RuntimeArmorRegistryModel Model, string OutputDirectory, string DefinitionPath);

/// <summary>Converts visible source Units through the existing direct-reuse writer, never editing the source Mod.</summary>
public sealed class CustomModelConversionService(StoragePaths paths, IModInformationReader reader)
{
	public Task<IReadOnlyList<EquipmentUnitCatalogEntry>> InspectAsync(ModEquipmentSourceFacts facts, CancellationToken token = default)
		=> InspectAsync([facts], token);

	public async Task<IReadOnlyList<EquipmentUnitCatalogEntry>> InspectAsync(
		IReadOnlyList<ModEquipmentSourceFacts> factsList, CancellationToken token = default)
	{
		ArgumentNullException.ThrowIfNull(factsList);
		if (factsList.Count == 0) return [];
		var keys = factsList
			.SelectMany(facts => facts.PreparedEntries.Values)
			.SelectMany(entries => entries)
			.Where(entry => entry.AssetKey.TypeId == PatchUnitMeshReader.UnitTypeId)
			.Select(entry => new AssetKey(entry.AssetKey.TypeId, entry.AssetKey.FileId))
			.ToHashSet();
		var ownership = await CoreServices.CreateAssetArchiveIndexService(paths).FindAssetArchivesAsync(keys, token);
		var merged = MergeCatalogEntries(factsList.SelectMany(facts => facts.SourceCandidates));
		return SelectSources(merged, ownership);
	}

	public static IReadOnlyList<EquipmentUnitCatalogEntry> SelectSources(
		IReadOnlyList<EquipmentUnitCatalogEntry> candidates, IReadOnlyList<AssetArchiveMatch> ownership)
	{
		// Shared Units alone cannot establish that a Mod replaces an archive.
		var exclusive = ownership.Where(match => match.Archives.Select(a => a.ArchiveId).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
			.Select(match => match.Archives[0].ArchiveId).ToHashSet(StringComparer.OrdinalIgnoreCase);
		return candidates.Where(candidate => exclusive.Contains(candidate.ArchiveId)
			&& (candidate.Category.Equals("Armor", StringComparison.OrdinalIgnoreCase)
				|| candidate.Category.Equals("Helmet", StringComparison.OrdinalIgnoreCase)))
			.OrderBy(candidate => candidate.DisplayName).ToArray();
	}

	/// <summary>
	/// 合并多条来源节点读出的装备目录：同一个 <c>ArchiveId</c> 在不同子级（如本体、上衣、裙子）里各自只占一部分部件，
	/// 按 Archive 去重时必须把各来源的 <see cref="EquipmentUnitCatalogEntry.Parts"/> 合并，不能只留第一份而丢掉子级部件。
	/// </summary>
	public static IReadOnlyList<EquipmentUnitCatalogEntry> MergeCatalogEntries(IEnumerable<EquipmentUnitCatalogEntry> entries)
	{
		ArgumentNullException.ThrowIfNull(entries);
		var merged = new List<EquipmentUnitCatalogEntry>();
		var indexByArchive = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		foreach (var entry in entries)
		{
			if (!indexByArchive.TryGetValue(entry.ArchiveId, out var index))
			{
				indexByArchive[entry.ArchiveId] = merged.Count;
				merged.Add(entry);
				continue;
			}

			var existing = merged[index];
			var parts = new List<EquipmentUnitPart>(existing.Parts);
			var seenParts = existing.Parts
				.Select(part => (part.UnitAssetKey, part.MeshInfoIndex, part.MeshId))
				.ToHashSet();
			foreach (var part in entry.Parts)
			{
				if (seenParts.Add((part.UnitAssetKey, part.MeshInfoIndex, part.MeshId)))
					parts.Add(part);
			}

			merged[index] = existing with { Parts = parts };
		}

		return merged;
	}

	public static CustomModelConversionPlan BuildPlan(EquipmentUnitCatalogEntry source, string name, string key,
		Func<string> nextId)
		=> BuildPlan([source], name, key, nextId);

	public static CustomModelConversionPlan BuildPlan(IReadOnlyList<EquipmentUnitCatalogEntry> sources, string name, string key,
		Func<string> nextId)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(name);
		ValidateSources(sources);
		var pieces = new List<RuntimeArmorRegistryModelPiece>();
		var mappings = new List<CrossArmorTransferMapping>();
		var targets = new List<EquipmentUnitPart>();
		var layers = new Dictionary<(uint Slot, uint Body), uint>();
		var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		foreach (var (source, original) in sources
			.SelectMany(source => source.Parts.Select(part => (source, part)))
			.Where(item => !item.part.IsCullingMesh)
			.GroupBy(item => item.part.UnitAssetKey)
			.Select(group => group.OrderByDescending(item => item.part.Confidence).First())
			.OrderByDescending(item => item.part.StoredBytes).ThenBy(item => item.part.UnitAssetKey.FileId))
		{
			var isHelmetSource = source.Category.Equals("Helmet", StringComparison.OrdinalIgnoreCase);
			var slot = isHelmetSource ? 0u : SlotFor(original);
			var body = isHelmetSource ? 3u : original.BodyVariant switch
			{
				UnitMeshBodyVariant.Stocky => 0u, UnitMeshBodyVariant.Slim => 1u,
				UnitMeshBodyVariant.Any => 3u,
				_ => throw new InvalidDataException($"Unit {original.UnitAssetKey.FileId:x16} 身形未知，不能安全转换。")
			};
			// Any occupies both columns; it must not overlap a concrete-body row.
			var layer = body == 3 ? Math.Max(layers.GetValueOrDefault((slot, 0u)), layers.GetValueOrDefault((slot, 1u)))
				: layers.GetValueOrDefault((slot, body));
			if (body == 3) { layers[(slot, 0)] = layer + 1; layers[(slot, 1)] = layer + 1; }
			else layers[(slot, body)] = layer + 1;
			var id = nextId();
			if (!usedIds.Add(id)) throw new InvalidDataException("生成了重复的自定义 Unit ID。");
			pieces.Add(new(body, id, slot, layer));
			var part = original with
			{
				UnitAssetKey = new AssetKey(PatchUnitMeshReader.UnitTypeId, ulong.Parse(id, NumberStyles.HexNumber)),
				PieceType = layer.ToString(CultureInfo.InvariantCulture),
				SharedArchiveIds = []
			};
			targets.Add(part);
			mappings.Add(new(new(part.UnitAssetKey), part, original, true, "保留来源 Unit 数据并分配新 ID",
				["custom-model:" + key], [name], true, false));
		}
		if (pieces.Count == 0) throw new InvalidDataException("所选 Archive 没有可转换的可见 Unit。");
		var target = new EquipmentUnitCatalogEntry("custom-model:" + key, "CustomModel", name, targets) { CustomModelKey = key };
		return new(new(key, null, pieces, name), new(sources, sources[0], [target], mappings, [], []));
	}

	private static void ValidateSources(IReadOnlyList<EquipmentUnitCatalogEntry> sources)
	{
		if (sources.Count == 0 || sources.Any(source => !source.Category.Equals("Armor", StringComparison.OrdinalIgnoreCase)
				&& !source.Category.Equals("Helmet", StringComparison.OrdinalIgnoreCase))
			|| sources.GroupBy(source => source.Category, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
			throw new InvalidDataException("请选择一份护甲、一份头盔或两者各一份。");
	}

	/// <summary>
	/// 部位 → 注册表槽位。映射只有 <see cref="ArmorStructure"/> 一份。
	/// 双肩是独立部位（8/9）、披风是 1，都不再折成躯干——折了之后运行时按
	/// (body, slot, piece_type) 匹配就会把肩甲当躯干件，挤占躯干的 unit 槽。
	/// </summary>
	private static uint SlotFor(EquipmentUnitPart part)
	{
		if (ArmorStructure.SlotOf(ArmorStructure.FromPartKind(part.PartKind)) is { } slot)
			return slot;

		// 认不出部位时，从语义名里再认一次（覆盖旧数据里的 Hip / Pelvis 等写法）。
		if (ArmorStructure.TryParse(part.SemanticName) is { } parsed
			&& ArmorStructure.SlotOf(parsed) is { } byName)
		{
			return byName;
		}

		// 真正的配件（plate / pad / pouch）没有独立槽位，只能挂在躯干上。
		// 这是唯一允许的折中，写在这里是为了让它显眼、可追踪。
		if (part.PartKind is UnitMeshPartKind.Accessory)
			return CustomizationKitSlot.Torso;

		throw new InvalidDataException($"无法确认 Unit {part.UnitAssetKey.FileId:x16} 的部位归属。");
	}

	public Task<CustomModelConversionResult> GenerateAsync(ModEquipmentSourceFacts facts, string archiveId,
		string name, string outputRoot, string gameData, CancellationToken token = default)
		=> GenerateAsync(facts, [archiveId], name, outputRoot, gameData, token);

	public async Task<CustomModelConversionResult> GenerateAsync(ModEquipmentSourceFacts facts, IReadOnlyList<string> archiveIds,
		string name, string outputRoot, string gameData, CancellationToken token = default,
		IProgress<CrossArmorTransferProgress>? progress = null)
	{
		var candidates = await InspectAsync(facts, token);
		var sources = archiveIds.Select(id => candidates.SingleOrDefault(item => item.ArchiveId.Equals(id, StringComparison.OrdinalIgnoreCase))
			?? throw new InvalidDataException("来源无效：必须存在仅属于该护甲/头盔 Archive 的 Unit。")).ToArray();
		ValidateSources(sources);
		if (facts.SourcePatchTocPaths.Count == 0)
			throw new InvalidDataException("来源 Mod 不包含 Patch。");
		// Use complete Unit payload size, not the original game's mesh size.
		var sizes = facts.PreparedEntries.Values.SelectMany(entries => entries)
			.GroupBy(e => new AssetKey(e.AssetKey.TypeId, e.AssetKey.FileId))
			.ToDictionary(g => g.Key, g => g.Max(e => (long)e.TocDataSize + e.StreamSize + e.GpuResourceSize));
		sources = sources.Select(source => source with { Parts = source.Parts.Select(p => p with { StoredBytes = sizes.GetValueOrDefault(p.UnitAssetKey) }).ToArray() }).ToArray();
		var registry = new RuntimeArmorRegistryService(paths);
		var snapshot = await registry.ReadSnapshotAsync(token);
		var forbidden = snapshot.Document.ModelDefinitions.SelectMany(m => m.Pieces ?? [])
			.Select(p => p.Unit).Concat(facts.PreparedEntries.Values.SelectMany(e => e).Select(e => e.AssetKey.FileId.ToString("x16")))
			.ToHashSet(StringComparer.OrdinalIgnoreCase);
		var ids = new Queue<string>();
		// A monotonically numbered block gives larger Units the earlier IDs.
		var seed = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)) & 0x7fffffffffff0000UL;
		for (ulong i = 1; i <= (ulong)sources.Sum(source => source.Parts.Count); i++)
		{
			var id = (seed + i).ToString("x16");
			if (forbidden.Contains(id)) throw new InvalidDataException("自定义 ID 冲突，请重新生成。");
			ids.Enqueue(id);
		}
		var key = "custom-" + Guid.NewGuid().ToString("N");
		var plan = BuildPlan(sources, name.Trim(), key, () => ids.Dequeue());
		var collisions = await CoreServices.CreateAssetArchiveIndexService(paths).FindAssetArchivesAsync(
			plan.Transfer.SelectedTargets.SelectMany(t => t.Parts).Select(p => p.UnitAssetKey).ToHashSet(), token);
		if (collisions.Any(match => match.Found)) throw new InvalidDataException("生成的 Unit ID 与原版资产冲突，请重试。");
		var safeName = string.Concat(name.Trim().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
		var output = Path.Combine(Path.GetFullPath(outputRoot), $"{safeName}-{DateTime.Now:yyyyMMdd-HHmmss}-{key[^6..]}");
		var sourceDirectories = facts.SourcePatchTocPaths.Select(p => Path.GetDirectoryName(Path.GetFullPath(p))!).ToArray();
		if (sourceDirectories.Any(dir => output.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
			|| output.StartsWith(Path.GetFullPath(gameData).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
			throw new InvalidDataException("输出位置不能位于来源 Mod 或游戏 data 内。");
		Directory.CreateDirectory(output);
		var stage = Path.Combine(output, ".conversion-source");
		var registered = false;
		try
		{
			progress?.Report(new("staging", "正在整理护甲与头盔来源资源", 0, 0, TimeSpan.Zero));
			// Combine split source patches before handing them to the existing writer.
			var winners = facts.PreparedEntries.Values.SelectMany(e => e)
				.GroupBy(e => e.AssetKey).Select(g => g.OrderBy(e => new PatchFileNameParser().Parse(e.SourceFileName).PatchIndex).Last()).ToArray();
			var combined = await new PatchSubsetWriter().WriteSelectedAsync(facts.SourcePatchTocPaths[0], stage,
				winners.Select(e => new PatchSubsetSelection(e.SourceFilePath, e.AssetKey)).ToArray(), cancellationToken: token);
			// Keep the loadable carrier separate from the selected armor identity.
			var stagedPath = Path.Combine(stage, CanonicalCrossArmorOrchestrator.ArmorOutputPatchFileName);
			if (!string.Equals(combined.TocFilePath, stagedPath, StringComparison.OrdinalIgnoreCase))
			{
				foreach (var suffix in new[] { "", ".gpu_resources", ".stream" })
					if (File.Exists(combined.TocFilePath + suffix)) File.Move(combined.TocFilePath + suffix, stagedPath + suffix);
			}
			var result = await CoreServices.CreateCanonicalCrossArmorOrchestrator(paths, reader).ExecuteAsync(
				new(stagedPath, gameData, output, plan.Transfer, Progress: progress, AutoHideUnmappedTargetUnits: false, ExpandLodFamilyMappings: false), token);
			if (!result.IsSuccessful) throw new InvalidDataException(string.Join("；", result.Issues.Select(i => i.Message)));

			// 物理参数容器（HD2PBX01）要跟着走：上面这一步是**按条目重新写 patch**，
			// 尾部附加的容器不会自动跟过来。不搬的话，"应用为 RE2310"之后的那份产物就没有物理参数，
			// 运行时只能退回外部 rig 文件——正是"换个模型要手动换参数"的病根。
			// 来源是 vpk2patch 的产物（`facts.SourcePatchTocPaths[0]`），容器就在它的 .gpu_resources 末尾。
			if (facts.SourcePatchTocPaths.Count > 0)
			{
				var carry = await PhysBoneCarrier
					.CarryForwardAsync(facts.SourcePatchTocPaths[0], output, token)
					.ConfigureAwait(false);
				if (carry.Patches > 0)
					progress?.Report(new("physbone", $"已把物理参数搬到 {carry.Patches} 个 patch（{carry.RigBytes} 字节）", 0, 0, TimeSpan.Zero));
			}

			var definition = Path.Combine(output, "custom-model.json");
			progress?.Report(new("registering", "正在保存自定义素体定义", 0, 0, TimeSpan.Zero));
			await File.WriteAllTextAsync(definition, JsonSerializer.Serialize(plan.Model, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }), token);
			// Re-read after generation, preserving edits made while the writer was running.
			var latest = await registry.ReadSnapshotAsync(token);
			// **同 key 就替换，不追加。** 追加会让"重跑同一次转换"在工作区里堆出同名的多份记录：
			// 界面上是两个一模一样的素体，用户不知道哪个在起作用，而删掉其中一个之后
			// 剩下的那份持有同一批 unit —— 归属与内容都对不上。
			var replaced = false;
			var merged = new RuntimeArmorRegistryModel[latest.Document.ModelDefinitions.Count];
			for (var index = 0; index < merged.Length; index++)
			{
				var existing = latest.Document.ModelDefinitions[index];
				if (string.Equals(existing.Key, plan.Model.Key, StringComparison.Ordinal))
				{
					merged[index] = plan.Model;
					replaced = true;
				}
				else merged[index] = existing;
			}
			var definitions = replaced ? merged : [.. merged, plan.Model];
			await registry.SaveWorkspaceAsync(latest.Document with { ModelDefinitions = definitions }, token);
			registered = true;
			return new(plan.Model, output, definition);
		}
		finally
		{
			// This fixed child contains only our staging copy, never source data.
			var resolvedStage = Path.GetFullPath(stage);
			if (!string.Equals(Path.GetDirectoryName(resolvedStage), Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase))
				throw new InvalidOperationException("临时输出目录边界校验失败。");
			try { if (Directory.Exists(resolvedStage)) Directory.Delete(resolvedStage, recursive: true); }
			catch (IOException) { /* A failed cleanup must not overwrite the generation result. */ }
			if (!registered)
				await File.WriteAllTextAsync(Path.Combine(output, "conversion-incomplete.txt"),
					"生成或素体登记未完成。请勿安装此输出。", CancellationToken.None);
		}
	}
}
