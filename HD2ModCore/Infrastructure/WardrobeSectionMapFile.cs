using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModCore.Domain;
using AdaptationScanner = HD2ModAdaptation.PatchReconstruction.PatchTocScanner;

namespace HD2ModCore.Infrastructure;

/// <summary>构建映射表时被跳过的 unit，以及跳过它的原因。</summary>
public sealed record WardrobeSectionMapSkippedUnit(string FileId, string Reason);

/// <summary>构建结果：文档本身 + 被跳过的 unit（跳过的必须能说出来，否则就是静默丢数据）。</summary>
public sealed record WardrobeSectionMapBuildResult(
	WardrobeSectionMapDocument Document,
	IReadOnlyList<WardrobeSectionMapSkippedUnit> Skipped);

/// <summary>
/// <c>sections.json</c> 的读写与构建。规格见
/// <c>HD2RuntimeArmorOverride/notes/wardrobe-schema-v2-20261017.md</c> §11–§12。
///
/// 这是**构建产物**：由 patch 现算出来，不手写。它存在的唯一理由是——
/// 掩码只记语义身份，编辑器和 CLI 需要一份"身份 → 偏移"的对照才能把点击翻译成写入；
/// 运行时不需要它，运行时自己从内存里的 TOC 走一遍（见 notes 里那份实测）。
///
/// 三个字段在这里被钉死成常量并**在读取时校验**：节记录大小、`numIndices` 偏移、
/// 偏移口径。它们是运行时硬编码的假设，如果哪天构建管线改了布局却让旧表继续通过，
/// 后果是"关掉了别的字段"——最难查、也最危险的一种失效。宁可直接拒绝读。
///
/// This is a build artefact computed from a patch, never hand-written. Its only job is to
/// map semantic identity to offsets for the editor and the CLI; the runtime walks the
/// in-memory TOC instead. The three layout constants are re-validated on read because they
/// are hard-coded runtime assumptions: a build that changed them must fail loudly here
/// rather than zero the wrong field later.
/// </summary>
public static class WardrobeSectionMapFile
{
	/// <summary>文件默认名，与 <c>wardrobe.masks</c> 放在一起。</summary>
	public const string FileName = "sections.json";

	/// <summary>上限：实测部署包 23 个 unit / 160 个 section 约 90 KiB，留足一个数量级。</summary>
	public const int MaximumBytes = 64 * 1024 * 1024;

	/// <summary>
	/// 序列化选项。命名策略用 camelCase 而不是逐字段写 <c>JsonPropertyName</c>：
	/// 记录的属性名本来就是规范名的 PascalCase 形式，一处策略就能保证两边永不走偏。
	/// </summary>
	public static JsonSerializerOptions JsonOptions { get; } = new()
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true,
		WriteIndented = true,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
		ReadCommentHandling = JsonCommentHandling.Skip,
		AllowTrailingCommas = true,
		// 中文名字（`猫耳CatEars`、`裙子关`）必须原样写进文件。
		// 默认编码器会把它们转成 \uXXXX——JSON 语义没错，但这份表是**给人看的构建产物**：
		// 排查"哪个开关关掉了哪一块"时要能直接读、能直接 grep。
		Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
	};

	// --- 构建 ---------------------------------------------------------------

	/// <summary>
	/// 从一个 patch 的 TOC 现算映射表。只读：打开文件、解析、返回，不写任何东西。
	/// 单个 unit 解析失败不会中断整次构建——一个坏 unit 不该让整份表产不出来，
	/// 但失败必须进 <c>Skipped</c>，否则用户会以为"这个 unit 没有 section"。
	/// </summary>
	/// <param name="unitNames">
	/// unit fileId → 源侧名字（bodypart 名或部位名）。给不出就留空：名字只影响显示，
	/// 不影响任何偏移，所以"拿不到名字"绝不该让这份表产不出来。
	/// </param>
	/// <param name="materialNames">
	/// 材质 id（<c>0x…</c> 或 16 位 hex）→ 源侧材质裸名。同上，纯显示用途。
	/// <para>
	/// 这两张表的键都是<b>宽松</b>的：大小写、带不带 <c>0x</c> 都接受，解析不了的行直接忽略。
	/// 因为它们由不同调用方（CLI、编辑器、脚本）拼出来，键的写法不该成为"名字丢了"的原因。
	/// </para>
	/// </param>
	public static async ValueTask<WardrobeSectionMapBuildResult> BuildAsync(
		string patchTocPath,
		CancellationToken cancellationToken = default,
		IReadOnlyDictionary<string, string>? unitNames = null,
		IReadOnlyDictionary<string, string>? materialNames = null,
		IReadOnlyDictionary<string, IReadOnlyList<WardrobeSectionSourceName>>? sectionNames = null,
		IReadOnlyDictionary<string, string>? sourceUnits = null)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(patchTocPath);
		var fullPath = Path.GetFullPath(patchTocPath);
		if (!File.Exists(fullPath))
			throw new FileNotFoundException($"找不到 patch 文件：{fullPath}", fullPath);

		var scanner = new AdaptationScanner();
		var entries = await scanner.ScanEntriesAsync(fullPath, cancellationToken).ConfigureAwait(false);
		var reader = new PatchUnitMeshReader();
		var units = new List<WardrobeSectionMapUnit>();
		var skipped = new List<WardrobeSectionMapSkippedUnit>();
		foreach (var entry in entries)
		{
			cancellationToken.ThrowIfCancellationRequested();
			if (entry.AssetKey.TypeId != PatchUnitMeshReader.UnitTypeId)
				continue;

			var fileId = entry.AssetKey.FileId.ToString("x16", CultureInfo.InvariantCulture);
			PatchUnitMesh unit;
			try
			{
				unit = await reader.ReadStructureOnlyAsync(entry, entries, PatchUnitDependencyPolicy.RequirePatchLocalComposite, cancellationToken)
					.ConfigureAwait(false);
			}
			catch (Exception exception) when (exception is InvalidDataException or NotSupportedException or ArgumentException or OverflowException)
			{
				// 解析失败是数据问题，不是程序错误：记下原因继续。
				skipped.Add(new WardrobeSectionMapSkippedUnit(fileId, $"解析失败：{exception.Message}"));
				continue;
			}

			var built = BuildUnit(fileId, unit.Model, unitNames, materialNames, sectionNames, sourceUnits);
			if (built is null)
			{
				skipped.Add(new WardrobeSectionMapSkippedUnit(fileId, "没有可用的 LOD 家族（缺 LOD0 或全部是静态件）"));
				continue;
			}

			units.Add(built);
		}

		// 排序：编辑器画树和 CLI 输出都需要稳定顺序，否则每次构建的 diff 都是噪音。
		units.Sort((left, right) => string.CompareOrdinal(left.FileId, right.FileId));
		var gpuPath = fullPath + ".gpu_resources";
		var document = new WardrobeSectionMapDocument(
			WardrobeSectionMapDocument.CurrentSchema,
			new WardrobeSectionMapPatch(
				fullPath,
				await Sha256Async(fullPath, cancellationToken).ConfigureAwait(false),
				new FileInfo(fullPath).Length,
				File.Exists(gpuPath) ? await Sha256Async(gpuPath, cancellationToken).ConfigureAwait(false) : null),
			WardrobeSectionMapDocument.ExpectedSectionRecordSize,
			WardrobeSectionMapDocument.ExpectedNumIndicesOffset,
			WardrobeSectionMapDocument.TocRelativeOffsets,
			units);
		return new WardrobeSectionMapBuildResult(document, skipped);
	}

	/// <summary>
	/// 从一个已解析的 unit 模型算出映射表条目。`internal` 是为了让
	/// <see cref="WardrobeSectionSource"/> 复用同一套规则——两边各写一份，
	/// 迟早会出现"编辑器看到的 section 数和 CLI 算出来的不一样"。
	/// </summary>
	internal static WardrobeSectionMapUnit? BuildUnit(
		string fileId,
		UnitMeshModel model,
		IReadOnlyDictionary<string, string>? unitNames = null,
		IReadOnlyDictionary<string, string>? materialNames = null,
		IReadOnlyDictionary<string, IReadOnlyList<WardrobeSectionSourceName>>? sectionNames = null,
		IReadOnlyDictionary<string, string>? sourceUnits = null)
	{
		// 只有 lod >= 0 的 mesh 属于 LOD 家族；lod = -1 的那些是独立的单节静态件。
		var family = model.Meshes.Where(mesh => mesh.LodIndex >= 0).OrderBy(mesh => mesh.LodIndex).ToArray();
		if (family.Length == 0)
			return null;

		// 基准 mesh = 0 级 LOD 里 section 最多的那个，与运行时的 canonical_mesh 规则一致。
		// 这条规则必须两边一模一样：不一致就会出现"编辑器关了 A、运行时关了 B"。
		var canonical = family
			.Where(mesh => mesh.LodIndex == 0)
			.OrderByDescending(mesh => mesh.Sections.Count)
			.ThenBy(mesh => mesh.Index)
			.FirstOrDefault();
		if (canonical is null)
			return null;

		var materialBySlot = model.Materials
			.GroupBy(binding => binding.SectionId)
			.ToDictionary(group => group.Key, group => group.First().MaterialId);
		var count = canonical.Sections.Count;
		var consistent = family.All(mesh => mesh.Sections.Count == count);
		var sections = new List<WardrobeSectionMapEntry>(count);
		for (var index = 0; index < count; index++)
		{
			var section = canonical.Sections[index];
			var toggles = new List<WardrobeSectionToggle>();
			// 只收数量与基准相等的 LOD：数量不等说明节序不可对齐，按同一下标写会关错几何。
			foreach (var mesh in family.Where(mesh => mesh.Sections.Count == count))
			{
				var target = mesh.Sections[index];
				// 节记录本身不存下标；下标就是它在本 mesh 节表里的位置。
				// 这里能直接用 index，是因为上面只收节数与基准相等的 LOD——数量不等就没法按下标对齐。
				toggles.Add(new WardrobeSectionToggle(
					mesh.LodIndex,
					mesh.Index,
					index,
					Hex(target.Offset + WardrobeSectionMapDocument.ExpectedNumIndicesOffset),
					target.NumIndices));
			}

			var materialId = materialBySlot.TryGetValue(section.MaterialSlotId, out var raw) ? raw : 0UL;
			var triangles = WardrobeSectionFingerprint.TrianglesFromIndexCount(section.NumIndices);
			sections.Add(new WardrobeSectionMapEntry(
				index,
				NormalizeMaterialId(materialId),
				triangles,
				Fingerprint(materialId, triangles),
				toggles)
			{
				// 名字只是显示用：查不到就留空，绝不因此少一个 section。
				// 逐节的名字优先（能分开"同一张底色上的三个部件"），退回按材质 id 的通用名字。
				SourceMaterial = LookupSectionName(sectionNames, fileId, index, materialId)
					?? LookupMaterialName(materialNames, materialId),
				// 源侧默认关闭的变体：写出去，供 wardrobe.json 取初值（见 SeedDefaultDisabledAsync）。
				DefaultDisabled = LookupSectionDefaultDisabled(sectionNames, fileId, index, materialId)
					? true
					: null,
			});
		}

		// unit 级语义取自 LOD0 的第一个 mesh，而不是上面那个"section 最多的"：
		// 定制信息（slot/bodyType/weight）在同一 unit 的各级 LOD 上一致，取谁都不会错，
		// 取第一个只是为了让结果与既有工具逐字相同。
		var head = model.Meshes.FirstOrDefault(mesh => mesh.LodIndex == 0) ?? model.Meshes.FirstOrDefault();
		var semantic = head?.SemanticInfo;
		return new WardrobeSectionMapUnit(
			fileId,
			semantic?.Slot ?? string.Empty,
			semantic?.PieceType ?? string.Empty,
			semantic?.BodyType ?? string.Empty,
			semantic?.Weight ?? string.Empty,
			count,
			consistent,
			sections)
		{
			SourceName = LookupUnitName(unitNames, fileId),
			SourceUnit = LookupSourceUnit(sourceUnits, fileId),
		};
	}

	/// <summary>
	/// 把一批身份写进表里：按 <c>fileId</c> 对齐，只改 unit 的
	/// <see cref="WardrobeSectionMapUnit.Slot"/> / <see cref="WardrobeSectionMapUnit.PieceType"/> /
	/// <see cref="WardrobeSectionMapUnit.BodyType"/> / <see cref="WardrobeSectionMapUnit.Weight"/>。
	/// <para>
	/// <b>为什么身份要由调用方给，而不是 <see cref="BuildAsync"/> 自己读。</b>身份来自"这份产物
	/// 是什么"，不是"这个 unit 的字节里有写什么"：legacy 来源的 unit 一律不带 customization，
	/// 于是同一份文件在 vpk2patch 里读得出、在 sectional 里读不出。转换器手里有拆件计划
	/// （它与 <c>custom-model.json</c> 同源），那才是权威描述。
	/// </para>
	/// <para>
	/// <b>纯函数</b>：不给身份（或给了空表）就原样返回，方便既有调用方零改动。
	/// 键的宽松归一与名字表同口径（大小写、带不带 <c>0x</c>）。
	/// </para>
	/// </summary>
	public static WardrobeSectionMapDocument ApplyUnitIdentities(
		WardrobeSectionMapDocument document,
		IReadOnlyDictionary<string, WardrobeSectionMapUnitIdentity>? identities)
	{
		ArgumentNullException.ThrowIfNull(document);
		if (identities is null || identities.Count == 0 || document.Units.Count == 0)
			return document;

		var units = document.Units
			.Select(unit => LookupIdentity(identities, unit.FileId) is { } identity
				? unit with
				{
					Slot = identity.Slot,
					PieceType = identity.PieceType,
					BodyType = identity.BodyType,
					Weight = identity.Weight,
				}
				: unit)
			.ToArray();
		return document with { Units = units };
	}

	private static WardrobeSectionMapUnitIdentity? LookupIdentity(
		IReadOnlyDictionary<string, WardrobeSectionMapUnitIdentity> identities,
		string fileId)
	{
		foreach (var (key, value) in identities)
		{
			if (string.Equals(NormalizeNameKey(key), NormalizeNameKey(fileId), StringComparison.Ordinal))
				return value;
		}

		return null;
	}

	/// <summary>
	/// 查"这个目标 unit 在来源侧是谁"。键的宽松归一与名字表同口径（大小写、带不带 <c>0x</c> 都接受）。
	/// 查不到就返回 <c>null</c>——那表示"没有对照信息"，而不是"它就是自己"。
	/// </summary>
	private static string? LookupSourceUnit(IReadOnlyDictionary<string, string>? sourceUnits, string fileId)
	{
		if (sourceUnits is null || sourceUnits.Count == 0)
			return null;
		foreach (var (key, value) in sourceUnits)
		{
			if (string.IsNullOrWhiteSpace(value))
				continue;
			if (string.Equals(NormalizeNameKey(key), NormalizeNameKey(fileId), StringComparison.Ordinal))
				return NormalizeNameKey(value);
		}

		return null;
	}

	/// <summary>
	/// 键的宽松归一：去空白、去 <c>0x</c> 前缀、转小写。
	/// <para>
	/// 这两张名字表由不同调用方拼出来（CLI 用 <c>0x…</c> 的材质 id、脚本可能直接抄十进制），
	/// 键的写法不该成为"名字静默丢掉"的原因。归一化只做这三件可预期的事，不做模糊匹配。
	/// </para>
	/// </summary>
	private static string NormalizeNameKey(string key)
	{
		var trimmed = key.Trim();
		if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
			trimmed = trimmed[2..];
		return trimmed.ToLowerInvariant();
	}

	private static string? LookupUnitName(IReadOnlyDictionary<string, string>? unitNames, string fileId)
	{
		if (unitNames is null || unitNames.Count == 0)
			return null;
		foreach (var (key, value) in unitNames)
		{
			if (string.IsNullOrWhiteSpace(value))
				continue;
			if (string.Equals(NormalizeNameKey(key), NormalizeNameKey(fileId), StringComparison.Ordinal))
				return value.Trim();
		}

		return null;
	}

	private static string? LookupMaterialName(IReadOnlyDictionary<string, string>? materialNames, ulong materialId)
	{
		if (materialNames is null || materialNames.Count == 0 || materialId == 0)
			return null;
		var wanted = NormalizeNameKey(NormalizeMaterialId(materialId));
		foreach (var (key, value) in materialNames)
		{
			if (string.IsNullOrWhiteSpace(value))
				continue;
			if (string.Equals(NormalizeNameKey(key), wanted, StringComparison.Ordinal))
				return value.Trim();
		}

		return null;
	}

	/// <summary>
	/// 逐节的源材质名。<b>必须自校验</b>：传进来的名字是按顺序对到 section 上的，
	/// 顺序一旦错位就会把开关接到别的部件上（而且不报错），所以这里要求
	/// "这一节实际绑的材质 id" 与 "那个源材质算出来的 id" 相等才采信名字。
	/// </summary>
	private static string? LookupSectionName(
		IReadOnlyDictionary<string, IReadOnlyList<WardrobeSectionSourceName>>? sectionNames,
		string fileId,
		int index,
		ulong materialId)
	{
		if (sectionNames is null || sectionNames.Count == 0 || materialId == 0)
			return null;
		IReadOnlyList<WardrobeSectionSourceName>? names = null;
		foreach (var (key, value) in sectionNames)
		{
			if (string.Equals(NormalizeNameKey(key), NormalizeNameKey(fileId), StringComparison.Ordinal))
			{
				names = value;
				break;
			}
		}

		if (names is null || index < 0 || index >= names.Count)
			return null;
		var candidate = names[index];
		if (candidate is null || string.IsNullOrWhiteSpace(candidate.Name))
			return null;
		var expected = NormalizeNameKey(candidate.MaterialId);
		var actual = NormalizeNameKey(NormalizeMaterialId(materialId));
		return string.Equals(expected, actual, StringComparison.Ordinal) ? candidate.Name.Trim() : null;
	}

	/// <summary>这一节是不是"源侧默认关闭"（只有名字与材质 id 都对得上才采信，理由同 <see cref="LookupSectionName"/>）。</summary>
	private static bool LookupSectionDefaultDisabled(
		IReadOnlyDictionary<string, IReadOnlyList<WardrobeSectionSourceName>>? sectionNames,
		string fileId,
		int index,
		ulong materialId)
	{
		if (sectionNames is null || sectionNames.Count == 0 || materialId == 0)
			return false;
		IReadOnlyList<WardrobeSectionSourceName>? names = null;
		foreach (var (key, value) in sectionNames)
		{
			if (string.Equals(NormalizeNameKey(key), NormalizeNameKey(fileId), StringComparison.Ordinal))
			{
				names = value;
				break;
			}
		}

		if (names is null || index < 0 || index >= names.Count)
			return false;
		var candidate = names[index];
		if (candidate is null || !candidate.DefaultDisabled)
			return false;
		var expected = NormalizeNameKey(candidate.MaterialId);
		var actual = NormalizeNameKey(NormalizeMaterialId(materialId));
		return string.Equals(expected, actual, StringComparison.Ordinal);
	}

	/// <summary>材质 ID 统一成 16 位小写 hex、不带 0x；解析不出来（全零）时写成 none。</summary>
	public static string NormalizeMaterialId(ulong materialId)
		=> materialId == 0
			? WardrobeSectionFingerprint.MissingMaterial
			: materialId.ToString("x16", CultureInfo.InvariantCulture);

	/// <summary>指纹一律走 <see cref="WardrobeSectionFingerprint"/>，绝不在这里另拼一套。</summary>
	public static string Fingerprint(ulong materialId, uint triangles)
		=> materialId == 0
			? WardrobeSectionFingerprint.FormatWithoutMaterial(triangles)
			: WardrobeSectionFingerprint.Format(materialId, triangles);

	private static string Hex(uint value) => "0x" + value.ToString("x8", CultureInfo.InvariantCulture);

	private static async ValueTask<string> Sha256Async(string path, CancellationToken cancellationToken)
	{
		await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
		var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
		return Convert.ToHexString(hash).ToLowerInvariant();
	}

	// --- 读写 ---------------------------------------------------------------

	public static string Serialize(WardrobeSectionMapDocument document)
	{
		ArgumentNullException.ThrowIfNull(document);
		return JsonSerializer.Serialize(document, JsonOptions) + "\n";
	}

	/// <summary>解析并校验布局常量与格式版本。任何一项不符都抛，不猜。</summary>
	public static WardrobeSectionMapDocument Parse(string text)
	{
		ArgumentNullException.ThrowIfNull(text);
		if (Encoding.UTF8.GetByteCount(text) > MaximumBytes)
			throw new InvalidDataException($"sections.json 超过 {MaximumBytes} 字节上限。");

		WardrobeSectionMapDocument? document;
		try
		{
			document = JsonSerializer.Deserialize<WardrobeSectionMapDocument>(text, JsonOptions);
		}
		catch (JsonException exception)
		{
			throw new InvalidDataException($"sections.json 不是合法的 JSON：{exception.Message}", exception);
		}

		if (document is null)
			throw new InvalidDataException("sections.json 内容为空。");
		if (!WardrobeSectionMapDocument.ReadableSchemas.Contains(document.Schema, StringComparer.Ordinal))
			throw new InvalidDataException(
				$"sections.json 的 schema 是 '{document.Schema}'，本程序只认 "
				+ $"{string.Join("、", WardrobeSectionMapDocument.ReadableSchemas.Select(item => $"'{item}'"))}；"
				+ "请用当前版本重新生成。");
		if (document.SectionRecordSize != WardrobeSectionMapDocument.ExpectedSectionRecordSize)
			throw new InvalidDataException(
				$"sections.json 的 sectionRecordSize 是 {document.SectionRecordSize}，运行时按 {WardrobeSectionMapDocument.ExpectedSectionRecordSize} 字节解析；拒绝使用。");
		if (document.NumIndicesOffsetInSection != WardrobeSectionMapDocument.ExpectedNumIndicesOffset)
			throw new InvalidDataException(
				$"sections.json 的 numIndicesOffsetInSection 是 {document.NumIndicesOffsetInSection}，运行时按 {WardrobeSectionMapDocument.ExpectedNumIndicesOffset} 写入；拒绝使用。");
		if (!string.Equals(document.Offsets, WardrobeSectionMapDocument.TocRelativeOffsets, StringComparison.Ordinal))
			throw new InvalidDataException(
				$"sections.json 的 offsets 是 '{document.Offsets}'，本程序只认 '{WardrobeSectionMapDocument.TocRelativeOffsets}'。");
		if (document.Patch is null || string.IsNullOrWhiteSpace(document.Patch.Sha256))
			throw new InvalidDataException("sections.json 缺少 patch.sha256：无法确认它对应哪份构建产物。");
		if (document.Units is null)
			throw new InvalidDataException("sections.json 缺少 units。");
		return document;
	}

	public static async ValueTask<WardrobeSectionMapDocument> ReadAsync(string path, CancellationToken cancellationToken = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		var fullPath = Path.GetFullPath(path);
		if (!File.Exists(fullPath))
			throw new FileNotFoundException($"找不到 section 映射表：{fullPath}", fullPath);
		var text = await File.ReadAllTextAsync(fullPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
		return Parse(text);
	}

	/// <summary>原子写：先写同目录临时文件再替换，避免编辑器读到半份表。</summary>
	public static async ValueTask WriteAsync(string path, WardrobeSectionMapDocument document, CancellationToken cancellationToken = default)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		ArgumentNullException.ThrowIfNull(document);
		var text = Serialize(document);
		if (Encoding.UTF8.GetByteCount(text) > MaximumBytes)
			throw new InvalidDataException($"sections.json 超过 {MaximumBytes} 字节上限：{path}");
		var fullPath = Path.GetFullPath(path);
		var directory = Path.GetDirectoryName(fullPath);
		if (!string.IsNullOrEmpty(directory))
			Directory.CreateDirectory(directory);
		var temporaryPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try
		{
			await File.WriteAllTextAsync(temporaryPath, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken)
				.ConfigureAwait(false);
			File.Move(temporaryPath, fullPath, overwrite: true);
		}
		finally
		{
			// 失败时不要留下临时文件：它们会被下次扫描当成垃圾，也会让目录变脏。
			if (File.Exists(temporaryPath))
				File.Delete(temporaryPath);
		}
	}

	// --- 多份映射表 ---------------------------------------------------------

	/// <summary>
	/// 把 <c>--sections</c> 的取值展开成一组文件：给文件就用文件，给目录就递归找
	/// <c>sections.json</c>。映射表随 mod 走（§11），所以"指向 mod 库"是最常用的用法，
	/// 用户不该为此记住每个 mod 的子目录名。
	/// </summary>
	public static IReadOnlyList<string> ResolvePaths(string path)
	{
		ArgumentException.ThrowIfNullOrWhiteSpace(path);
		var fullPath = Path.GetFullPath(path);
		if (File.Exists(fullPath))
			return new[] { fullPath };
		if (!Directory.Exists(fullPath))
			throw new FileNotFoundException($"找不到 section 映射表，也不是目录：{fullPath}", fullPath);
		var found = Directory
			.EnumerateFiles(fullPath, FileName, SearchOption.AllDirectories)
			.OrderBy(candidate => candidate, StringComparer.OrdinalIgnoreCase)
			.ToArray();
		if (found.Length == 0)
			throw new FileNotFoundException($"目录下没有任何 {FileName}：{fullPath}", fullPath);
		return found;
	}

	/// <summary>按路径批量读取（文件或目录）。</summary>
	public static async ValueTask<IReadOnlyList<WardrobeSectionMapDocument>> ReadManyAsync(
		string path,
		CancellationToken cancellationToken = default)
	{
		var paths = ResolvePaths(path);
		var documents = new List<WardrobeSectionMapDocument>(paths.Count);
		foreach (var item in paths)
			documents.Add(await ReadAsync(item, cancellationToken).ConfigureAwait(false));
		return documents;
	}
}
