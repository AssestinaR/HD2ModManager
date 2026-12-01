using System.Security.Cryptography;
using System.Text;
using HD2ModAdaptation.PatchReconstruction;
using HD2ModAdaptation.PatchReconstruction.UnitMesh;
using HD2ModAdaptation.PatchReconstruction.UnitMesh.Canonical;
using HD2SourceModel;
using HD2SourceMigration.Retarget;
using HD2SourceMigration.Segmentation;

namespace HD2SourceMigration.VpkConversion;

/// <summary>某个部位/配件用哪个游戏本体 Unit 当结构外壳。</summary>
/// <param name="ArchiveName">游戏存档名。</param>
/// <param name="FileId">Unit 的 fileId。</param>
/// <param name="Model">已解析的 Unit 模型。</param>
/// <param name="TocData">原始 TocData，作为字节保留基线。</param>
/// <param name="Unknown1To4">原条目的四个未知字段，原样带过去。</param>
public sealed record UnitDonor(
	string ArchiveName,
	ulong FileId,
	UnitMeshModel Model,
	byte[] TocData,
	ulong Unknown1,
	ulong Unknown2,
	uint Unknown3,
	uint Unknown4);

/// <summary>一个要写成 Unit 的部件：它的网格分组 + 目标槽位 + 用哪个外壳。</summary>
/// <summary>
/// 把一个 Unit 的**身份**钉死成"某件目标护甲自己的那一行"。
/// <para>
/// 默认情况下 Unit id = 随机种子 + 序号，<c>CustomizationInfo.BodyType</c> 一律写
/// <c>Any</c>——那是"自定义素体"的形态。而当这个 Unit 要**直接顶替某件游戏护甲自己的
/// Unit 槽位**时，这两样都必须跟着目标走：id 用目标的那个，身形/槽位/重量/层也用目标
/// 那一行的真实值。否则产出的 Unit 与它所占的槽位在字段上互相矛盾。
/// </para>
/// <para>
/// 四个 <c>*Name</c> 都是**完整的** customization 字符串（含
/// <c>HelldiverCustomization…_</c> 前缀），直接取自目标 Unit 的 TocData，避免在这里
/// 再维护一份枚举 ↔ 字符串的映射。
/// </para>
/// </summary>
public sealed record VpkUnitIdentityOverride(
	string UnitId,
	string BodyTypeName,
	string SlotName,
	string PieceTypeName,
	string WeightName);

public sealed record VpkUnitPlan(
	MeshGroup Group,
	UnitDonor Donor,
	string SlotName,
	string PieceTypeName,
	VpkUnitIdentityOverride? Identity = null);

/// <summary>
/// 一条运行时护甲注册表的 piece。
/// <para>
/// <b>为什么 body 不能统一填 3（Any）。</b>注册表不是"独立声明"，而是<b>注入目标护甲套件的行</b>：
/// <c>armor_registry_composition.lua</c> 用
/// <c>by_position[body..':'..slot..':'..piece_type]</c> 去目标套件里找模板，
/// 找不到就 <c>string.rep('\0', 96)</c> 造一个全零 Piece——Unit ID 之外的东西（资源引用、
/// 色调、保留位）全没了，上机就是一团乱七八糟的三角形。
/// </para>
/// <para>
/// 所以本体部位必须<b>按目标原生行</b>声明：HD2 的原生护甲是按身形分行存的，
/// 一个本体部位要出 <c>body=0</c>（Stocky）与 <c>body=1</c>（Slim）两条，各指向同一个 Unit。
/// 头盔是例外——Lua 会把 <c>body=3</c> 的 slot 0 展开到目标的原生 body 行。
/// 配件才用 <c>body=3</c>（Any），层号从 1 起，那是真正新增的位点。
/// </para>
/// </summary>
public sealed record VpkRegistryPiece(uint Body, uint Slot, uint PieceType, bool IsDefaultBase)
{
	/// <summary>
	/// 这一件是**被挪过来的**时，写下它原来的格子（形如 <c>slot0/layer0</c>）。
	/// <para>
	/// 只给"头身合并"用：素体的头原本是「头盔槽 / 层 0」，合并后被挪到胸部的某个空层。
	/// 没有这个字段，事后没人能证明"胸甲层 1 的那件就是头盔层 0 挪过去的"——看到的只是
	/// 两条互不相干的记录。空 = 原生件。
	/// </para>
	/// </summary>
	public string? MovedFrom { get; init; }
}

/// <summary>
/// 一个 section 在源侧是谁：材质裸名 + 它算出来的材质 id。
/// <para>
/// <b>为什么要逐节记。</b>多个源材质可能算出同一个材质 id（同一张底色、同样的模板与后缀）——
/// 实测 Manuka 的 <c>c_white_a</c> / <c>c_white_a_ear</c> / <c>c_white_a_tail</c> 共用一张
/// <c>C_White_A</c>。只按 id 反查名字，"关猫耳"会连尾巴一起关；逐节记才能把它们分开。
/// </para>
/// </summary>
public sealed record VpkSectionSource(string MaterialName, ulong MaterialId)
{
	/// <summary>
	/// 这一段是**源侧默认关闭**的可切换部件变体（bodygroup 的非默认 submodel）。
	/// <para>
	/// 它进包是为了"能打开"，默认必须是关的 —— 源头是 <see cref="SourceSegmentation"/> 的
	/// <c>DefaultOffVariants</c>，去向是 <c>sections.json</c> 的 <c>defaultDisabled</c>
	/// 与 mod 的 <c>wardrobe.json</c>。
	/// </para>
	/// </summary>
	public bool DefaultDisabled { get; init; }
}

/// <summary>
/// 一个部件的产出记录。
/// <para>
/// <see cref="RegistryPieces"/> 是运行时护甲注册表的条目，不是 Unit 自己的 <c>CustomizationInfo</c>
/// ——两者是不同的轴：前者决定"游戏里哪个槽位/哪一层显示什么"，后者是游戏自带护甲组合用的语义标签。
/// 把它们一起返回，是为了让调用方能<b>登记素体</b>（写工作区），否则 Patch 里有一堆没人引用的 Unit。
/// </para>
/// </summary>
public sealed record VpkUnitOutcome(
	string Name,
	string UnitId,
	BodyRegion Region,
	uint Slot,
	IReadOnlyList<VpkRegistryPiece> RegistryPieces,
	int VertexCount,
	int TriangleCount,
	int TocBytes,
	int GpuBytes,
	IReadOnlyList<string> Diagnostics)
{
	public bool IsValid => Diagnostics.Count == 0;

	/// <summary>
	/// 逐 section 的源材质（下标 = section 下标）。空表示"这次转换没有材质表可对"。
	/// <para>用途是给 <c>sections.json</c> 起名，从而让组件开关能精确到"猫耳"而不是"共用这张底色的所有东西"。</para>
	/// </summary>
	public IReadOnlyList<VpkSectionSource> SectionSources { get; init; } = [];

	/// <summary>
	/// 这一件**真正带进产物**的物理（jiggle）骨根数；<see langword="null"/> = 本套模型没有物理骨。
	/// <para>
	/// <b>为什么值得单独报一列。</b>它是"每件只带自己用得到的骨"这条改法的唯一直接证据：
	/// 总和应该显著小于 <c>件数 × 容器骨数</c>（实测 Lunalice：7 件、容器 57 骨，
	/// 改前每件 57，改后每件只有自己那块布料的几根~十几根）。运行时日志里的
	/// <c>已挂载 N 个 unit / T 条链</c> 就是按这份骨表算出来的，两边对得上才说明链路是通的。
	/// </para>
	/// </summary>
	public int? ExtraBoneCount { get; init; }
}

/// <summary>
/// 一个源材质 → 一个 HD2 材质的对应关系。
/// <para>
/// <b>为什么要把这个报出来。</b>没有它，"某个部位贴图不对"这条反馈就无从下手 ——
/// 材质 id 是从 <c>$basetexture</c> 哈希出来的，**看 id 完全认不出它是谁**。
/// 有了这张对照表，就能从"耳朵不对"直接落到某个源材质名上。
/// </para>
/// </summary>
public sealed record VpkMaterialOutcome(
	int SourceMaterialIndex,
	string SourceMaterialName,
	ulong MaterialId,
	string TemplateName,
	string BaseTexture,
	int? MergedIntoSourceIndex)
{
	/// <summary>
	/// 这个材质有没有被<b>写进本次产出的 patch</b>。
	/// <para>
	/// 模型 patch 会算出所有被引用材质的 id（Unit 必须引用它们），但一个都不写——
	/// 材质归材质 patch 所有。这一列就是为了让"算过但没写"和"根本没算出来"分得开。
	/// </para>
	/// </summary>
	public bool Emitted { get; init; }

	/// <summary>
	/// 这个材质是不是<b>兜底灰占位</b>（模型要它、但没有任何来源提供）。
	/// <para>
	/// 单独一列而不是靠"名字看着像不像"去猜：占位材质<b>确实写进了 patch</b>，
	/// 所以它在 <see cref="Emitted"/> 上是 true —— 只看那一列会把占位当成"真实落地"。
	/// 用户看着报告逐行核对时，这一列是唯一能指出"这行的颜色不是源侧那个"的东西。
	/// </para>
	/// </summary>
	public bool Placeholder { get; init; }

	/// <summary>
	/// 这个材质属于哪个材质预设（mdl skin family 的下标）。
	/// <c>null</c> = 这次转换没有预设（单族模型 / 老包），此时它就是普通材质。
	/// </summary>
	public int? PresetIndex { get; init; }

	/// <summary>预设名（派生自包内目录名）。<c>null</c> = 派生不出来，报告里按"预设 N"称呼。</summary>
	public string? PresetName { get; init; }

	/// <summary><c>-1</c> 表示这个材质不是模型引用的，而是本 VPK 自己带的（模型没用到的那些）。</summary>
	public bool UsedByModel => SourceMaterialIndex >= 0;
}

/// <summary>一张贴图的产出记录。同样是为了让"没写"有明确理由，而不是靠猜。</summary>
public sealed record VpkTextureOutcome(string Name, ulong Id, string Origin, bool Emitted, string Reason);

/// <summary>
/// 材质的**总账**：模型要多少、落地多少、差的是哪几类。
/// <para>
/// <b>为什么必须有。</b>「少女前线2 夏安」那种包上机后一片紫块，而转换报告只写了
/// "31 个材质"——没写"模型要 51 个"。差的那 20 个里有两类完全不同的东西：
/// </para>
/// <list type="bullet">
/// <item><b><see cref="NoDraw"/></b>：源侧自己写着 <c>$no_draw</c>。在 L4D2 里这是
/// "这块网格不绘制"，常常被用来做<b>网格变体选择</b>（P1/P2/P3 三套衣服共存，靠材质决定哪套可见）。
/// HD2 没有等价物，所以按 <see cref="NoDrawPolicy"/> 落地：默认<b>保留几何 + 材质不显示</b>
/// （画面与源侧一致，数据不丢），`--no-draw show` 则照常显示、`drop` 才连几何一起丢。</item>
/// <item><b><see cref="Missing"/></b>：模型引用了、但谁都解析不出来（包里没有 / 合成失败）。这是真缺失。</item>
/// </list>
/// </summary>
public sealed record VpkMaterialGap(
	int RequiredCount,
	int ResolvedCount,
	IReadOnlyList<string> NoDraw,
	IReadOnlyList<string> Missing,
	IReadOnlyList<string>? Fallback = null)
{
	/// <summary>用了兜底灰材质的源材质名（模型要它、但谁都没提供）。</summary>
	public IReadOnlyList<string> FallbackMaterials => Fallback ?? [];

	/// <summary>
	/// 模型要的材质里，有多少<b>没有真实材质</b>
	/// （<see cref="NoDraw"/> ∪ <see cref="Missing"/> ∪ <see cref="FallbackMaterials"/>）。
	/// <para>
	/// ⚠️ 兜底材质虽然是"看得见的占位"，但它<b>不是</b>源侧那个材质 —— 颜色、图案、金属度
	/// 全都不对。把它算进"解决"会让总账显示"全部落地"，而那正是需要被看见的那种问题。
	/// </para>
	/// </summary>
	public int UnresolvedCount => RequiredCount - ResolvedCount;

	public bool IsClean => UnresolvedCount <= 0;
}

public sealed record VpkPackageResult(
	string? TocPath,
	IReadOnlyList<VpkUnitOutcome> Units,
	IReadOnlyList<string> Diagnostics)
{
	/// <summary>
	/// 这次产出<b>至少写出了一个 patch</b> 且没有诊断。
	/// <para>
	/// 不能要求 <see cref="TocPath"/> 非空：材质 patch（纯贴图包、纯材质包）没有 Unit，
	/// 但它们是完全合法的产出。
	/// </para>
	/// </summary>
	public bool IsValid => Diagnostics.Count == 0 && (TocPath is not null || MaterialPackPath is not null);

	/// <summary>本次生成的素体 Key。登记时用它把 Unit 与素体关联起来。</summary>
	public string? ModelKey { get; init; }

	/// <summary>
	/// 材质包的 patch 路径（**与 Unit patch 分开的文件**）。
	/// <para>
	/// 约定：一次导入 = 一个 VPK = 一个 patch。材质来自<b>别的</b> VPK，所以它们是外部材质包，
	/// 不能塞进 Unit patch。Unit patch 里对 MaterialId 的引用在部署时由材质包解析。
	/// </para>
	/// <para>
	/// <b>为什么是复数。</b>模型带材质预设（mdl 的 skin family 表）时，一个材质 VPK 要出
	/// <b>一个预设一个 patch</b>：第 0 个是基底（装全部槽位材质），其余只装本族换掉的槽 ——
	/// 部署时按顺序覆盖同 id 的内容。只有一族（绝大多数包）时这里就一项。
	/// </para>
	/// </summary>
	public IReadOnlyList<string> MaterialPackPaths { get; init; } = [];

	/// <summary>第一个材质包。<b>只关心"有没有材质"的调用方用它</b>；要逐预设处理请用 <see cref="MaterialPackPaths"/>。</summary>
	public string? MaterialPackPath => MaterialPackPaths.Count == 0 ? null : MaterialPackPaths[0];

	public int MaterialCount { get; init; }

	public int TextureCount { get; init; }

	/// <summary>源材质 → HD2 材质的对照表。诊断"某部位贴图不对"时按它定位。</summary>
	public IReadOnlyList<VpkMaterialOutcome> Materials { get; init; } = [];

	/// <summary>贴图对照表（含"没写进去"的那些及其理由）。</summary>
	public IReadOnlyList<VpkTextureOutcome> Textures { get; init; } = [];

	/// <summary>
	/// <b>降级</b>问题：patch 写出来了，但有东西没到位（某个材质解析不出来、某张贴图缺来源）。
	/// <para>
	/// 与 <see cref="Diagnostics"/> 分开是刻意的。诊断是"这件事做不成"，必须中止；
	/// 而一百个材质里有两个读不到，正确的反应是<b>把包写出来、把问题喊出来</b>——
	/// 中止只会让人连"到底哪几个坏了"都看不到。
	/// </para>
	/// </summary>
	public IReadOnlyList<string> Warnings { get; init; } = [];

	/// <summary>
	/// <b>跳过</b>的东西：源侧本来就写着"别画"（<c>$no_draw</c>），不是问题，也不该进 <see cref="Warnings"/>。
	/// <para>
	/// 分开的理由是<b>别训练人忽略警告</b>。把"源侧要求不绘制"和"某个材质读不到"混在一列里，
	/// 时间一长这一列就没人看了——而那正是真正的问题藏进去的地方。
	/// </para>
	/// </summary>
	public IReadOnlyList<string> Skipped { get; init; } = [];

	/// <summary>
	/// 材质总账：模型要多少、落地多少、差的是哪几类（<c>$no_draw</c> vs 真缺失）。
	/// <para>
	/// <b>这是"上机紫块"的唯一诚实答案。</b>以前只报"写了 N 个材质"，读者无从判断够不够；
	/// 有了这份总账，"要 51 / 落地 39 / 12 个是源侧 <c>$no_draw</c>"一行就能说清问题在哪。
	/// </para>
	/// </summary>
	public VpkMaterialGap? MaterialGap { get; init; }
}

/// <summary>
/// 把切分好的部件写成一个新的 Patch 包。
/// <para>
/// 每个 Unit 拿一个<b>全新的随机 AssetKey</b>——这是"自定义素体"的前提：它是新资产，不是覆盖原版。
/// ID 用固定种子的递增块（与 <c>CustomModelConversionService</c> 同一思路），这样同一次转换的产物
/// 之间不会撞号，而且整体可复现。调用方负责再与原版资产做一次冲突检查。
/// </para>
/// <para>
/// <b>输出范围（<c>materialScope</c>）。</b>这是"一个 VPK 一个 patch，只含它自己的资源"这条约定的落点：
/// </para>
/// <list type="bullet">
/// <item>给 <c>null</c>：旧行为，把用到的材质全部写进一个合并材质包（只有 <c>source convert</c> 用它）。</item>
/// <item>给一个 <see cref="SourceMaterialSource.ScopedTo"/> 视图：<b>只写这个 VPK 自己的</b>材质与贴图。
/// 模型 VPK 因此产出"零材质零贴图"的纯 unit patch；材质 VPK 产出纯材质/纯贴图 patch。</item>
/// </list>
/// </summary>
public sealed class VpkPatchAssembler
{
	/// <summary>诊断探针文件写入的串行化锁（装配可能并行）。</summary>
	private static readonly object MarkerLock = new();
	/// <param name="avatarTransformInfo">HD2 avatar 骨架，会被并进每个外壳的 TransformInfo。</param>
	/// <param name="headerTemplateTocData">输出 Patch 的头部模板（用外壳所在存档的 TOC）。</param>
	/// <param name="patchFileName">
	/// Unit patch 的输出文件名，形如 <c>9ba626afa44a3aa3.patch_0</c>。
	/// <c>null</c> 表示<b>本次不出 Unit patch</b>（纯材质/纯贴图 VPK）；此时 <paramref name="plans"/> 必须为空。
	/// </param>
	/// <param name="modelKey">素体 Key（形如 <c>custom-&lt;guid&gt;</c>）。由调用方生成并负责登记。</param>
	/// <param name="sourceMaterialNames">
	/// 源模型的材质裸名表（下标 = <c>RetargetedSection.SourceMaterialIndex</c>），
	/// 来自 <c>SourceModelDocument.MaterialPaths</c>。
	/// </param>
	/// <param name="materialScope">
	/// 输出范围。见类型注释。给定时它<b>必须</b>是一个 <see cref="SourceMaterialSource.ScopedTo"/> 视图，
	/// 否则"这个 VPK 自己带了什么"无从判断。
	/// </param>
	/// <param name="idNamespace">
	/// 材质/贴图 id 的命名空间（见 <see cref="Hd2AssetId.NamespaceFor"/>）。
	/// 给了 <paramref name="materialConverter"/> 时以它的为准——两边不一致会让"去重判断用的 id"
	/// 与"真正写进包的 id"不是同一个，那种错只会表现为"同一张图写了两遍"或"漏写"。
	/// </param>
	/// <param name="onProgress">
	/// 进度回调：<c>(阶段键, 已完成, 总数)</c>。阶段键是稳定的英文标识：<c>materials</c> / <c>textures</c> / <c>units</c>。
	/// <para>
	/// <b>为什么由装配器报而不是让调用方猜。</b>一次转换里最长的两段（逐材质跑 texconv、逐 Unit
	/// 写几何）在装配器内部，而且都是并行的——调用方只能看到"进了这一步、还没出来"。4K 材质包这一段
	/// 有 55 秒，没有计数的话进度条就是钉在原地的。
	/// </para>
	/// <para>回调会在<b>工作线程</b>上被调用，实现方自己负责封送。</para>
	/// </param>
	/// <summary>
	/// 头身合并：把"头"那一件从「头盔槽 / 层 0」挪到胸部槽位的**第一个空层**，并记下原格子。
	/// <para>
	/// <b>为什么扫空位而不是写死层 1。</b>素体的胸部默认只有本体件（层 0），所以第一个空位通常
	/// 就是 1；但有的素体还带胸部护甲件（层 1 已被占），写死就会把那件盖掉。这里扫 0→1→2，
	/// 全被占用就**明确报错**——静默合并等于悄悄丢一件，用户只会看到"有块东西不见了"。
	/// </para>
	/// <para>
	/// <b>为什么要写 <see cref="VpkRegistryPiece.MovedFrom"/>。</b>合并后注册表里只剩一条
	/// "胸部的某层有件"，没有这个字段就没人能证明它是头盔层 0 挪过来的，也没法据此还原。
	/// </para>
	/// </summary>
	internal static IReadOnlyList<VpkRegistryPiece> MoveHeadToFirstFreeTorsoLayer(
		IReadOnlyList<VpkRegistryPiece> pieces,
		int headIndex,
		uint torsoSlot,
		int maxLayer = 2)
	{
		ArgumentNullException.ThrowIfNull(pieces);
		if (headIndex < 0 || headIndex >= pieces.Count)
			throw new ArgumentOutOfRangeException(nameof(headIndex));

		var used = new HashSet<uint>();
		for (var i = 0; i < pieces.Count; i++)
		{
			if (i == headIndex) continue;
			if (pieces[i].Slot == torsoSlot) used.Add(pieces[i].PieceType);
		}

		var head = pieces[headIndex];
		for (uint layer = 0; layer <= maxLayer; layer++)
		{
			if (used.Contains(layer)) continue;
			var moved = new VpkRegistryPiece[pieces.Count];
			for (var i = 0; i < pieces.Count; i++)
			{
				moved[i] = i == headIndex
					? pieces[i] with
					{
						Slot = torsoSlot,
						PieceType = layer,
						MovedFrom = $"slot{head.Slot}/layer{head.PieceType}",
					}
					: pieces[i];
			}

			return moved;
		}

		throw new InvalidOperationException(
			$"头身合并失败：胸部槽位（slot {torsoSlot}）的 0..{maxLayer} 层都已占用，没有空位放头。"
			+ "请先去掉一件胸部护甲件，或关闭「将头盔合并到身体」。");
	}

	/// <summary>
	/// 头身合并的落点：头件所在的 plan 与胸部槽位都从**计划本身**算，不写死槽位号。
	/// </summary>
	private static void MergeHeadIntoTorso(
		IReadOnlyList<VpkUnitPlan> plans,
		IReadOnlyList<VpkRegistryPiece>[] registryPiecesByPlan)
	{
		var headIndex = -1;
		uint? torsoSlot = null;
		for (var i = 0; i < plans.Count; i++)
		{
			if (plans[i].Group.Kind != MeshGroupKind.BodyPart) continue;
			if (plans[i].Group.Region == BodyRegion.Head && headIndex < 0) headIndex = i;
			if (plans[i].Group.Region == BodyRegion.Chest && registryPiecesByPlan[i] is { Count: > 0 })
				torsoSlot ??= registryPiecesByPlan[i][0].Slot;
		}

		if (headIndex < 0 || registryPiecesByPlan[headIndex] is not { Count: > 0 }) return;
		if (torsoSlot is null)
		{
			throw new InvalidOperationException(
				"头身合并失败：这个模型没有胸部部件，没有可以放头的地方。");
		}

		// 占用情况要按**整具模型**算：胸部层可能被任何一个 plan 的件占着。
		var flat = new List<VpkRegistryPiece>();
		var offsets = new int[registryPiecesByPlan.Length];
		for (var i = 0; i < registryPiecesByPlan.Length; i++)
		{
			offsets[i] = flat.Count;
			if (registryPiecesByPlan[i] is { } pieces) flat.AddRange(pieces);
		}

		var merged = MoveHeadToFirstFreeTorsoLayer(flat, offsets[headIndex], torsoSlot.Value);
		var cursor = 0;
		for (var i = 0; i < registryPiecesByPlan.Length; i++)
		{
			var count = registryPiecesByPlan[i]?.Count ?? 0;
			registryPiecesByPlan[i] = merged.Skip(cursor).Take(count).ToArray();
			cursor += count;
		}
	}

	public async ValueTask<VpkPackageResult> AssembleAsync(
		IReadOnlyList<VpkUnitPlan> plans,
		RetargetResult? retarget,
		SourceGeometry? geometry,
		UnitTransformInfo? avatarTransformInfo,
		byte[]? headerTemplateTocData,
		string outputDirectory,
		string? patchFileName,
		string modelKey,
		IReadOnlyList<string>? forbiddenUnitIds = null,
		CancellationToken cancellationToken = default,
		IReadOnlyList<string>? sourceMaterialNames = null,
		SourceMaterialConverter? materialConverter = null,
		string? materialPackFileName = null,
		ulong? unitIdSeed = null,
		SourceMaterialSource? materialScope = null,
		string? idNamespace = null,
		NoDrawPolicy noDrawPolicy = NoDrawPolicy.Show,
		// 眼球 UV 投影用的"右/上"方向（见 EyeFrame）。缺省时由 EyeUv 从眼球形状推。
		EyeFrame? eyeFrame = null,
		// 要把「镂空」变成几何的材质（见 CutoutMesh）。空 = 不做，行为与以前完全一致。
		IReadOnlyCollection<string>? cutoutGeometryMaterials = null,
		// 头身合并：把头的注册件从「头盔槽 / 层 0」挪到胸部的第一个空层（见 MergeHeadIntoTorso）。
		// **不改 patch 字节**，只改注册表条目，于是头盔 item 没有模型、头跟着护甲走。
		bool mergeHeadIntoTorso = false,
		// 材质预设（mdl 的 skin family 表，由调用方从**队列里的模型**算好，见 MaterialPresetPlan）。
		// 非空且这次转换没有 Unit 时，材质会被拆成"一个预设一个 patch"。
		IReadOnlyList<MaterialPreset>? materialPresets = null,
		// bodygroup 变体 → section 分段（见 SourceSegmentation.MergeResult 的两个同名字段）。
		// 给了它，同一个材质下的不同变体会各成一段，并且非默认变体带上"默认关"标记。
		IReadOnlyDictionary<int, int>? variantByTriangle = null,
		IReadOnlySet<int>? defaultOffVariants = null,
		Action<string, int, int>? onProgress = null)
	{
		ArgumentNullException.ThrowIfNull(plans);
		ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
		if (plans.Count != 0)
		{
			ArgumentNullException.ThrowIfNull(retarget);
			ArgumentNullException.ThrowIfNull(geometry);
			ArgumentNullException.ThrowIfNull(avatarTransformInfo);
			ArgumentException.ThrowIfNullOrWhiteSpace(patchFileName);
		}

		// **这里不再做任何"该不该镂空"的统计判定。**
		//
		// 2026-11-14 结论（有据、实机确认）：源侧规则（自己底图的 alpha 在 0.5 处硬裁）本身
		// 就能复现观感 —— 项链裁 38.4% / 胸挂 3.1% / 耳坠 2.5%，与 L4D2 的"链条 / 完整 / 完整"一致。
		// 曾经在这里按"顶点比例 / 面积比例 / 最大连片空白"判定，全部失败：统计量在错误的 V 方向下计算，
		// 且真镂空与误用 alpha 的分布重叠。详见 docs/agent/hd2-mourningveil-cutout-forensics-20261114.md。


		if (Environment.GetEnvironmentVariable("HD2_MARK_FILE") is { Length: > 0 } markFile)
		{
			lock (MarkerLock)
			{
				File.AppendAllText(markFile,
					$"assemble dir={Path.GetFileName(outputDirectory.TrimEnd(Path.DirectorySeparatorChar))}"
					+ $" plans={plans.Count}"
					+ $" geomTris={(geometry is null ? "null" : geometry.Triangles.Count.ToString())}"
					+ $" mats={(sourceMaterialNames is null ? "null" : sourceMaterialNames.Count.ToString())}"
					+ $" opaqueRules={(materialConverter is null ? "no-converter" : materialConverter.OpaqueMaterialCount.ToString())}"
					+ Environment.NewLine,
					System.Text.Encoding.UTF8);
			}
		}

		if (materialScope is not null && materialScope.PrimaryVpkPath is null)
			throw new ArgumentException(
				"materialScope 必须是一个 ScopedTo() 视图——整批视图没有\"自己带了什么\"这个概念。",
				nameof(materialScope));

		var diagnostics = new List<string>();
		var warnings = new List<string>();
		var skipped = new List<string>();
		// 成功写进 session 的 Unit 数（= `units` 里 `IsValid` 的那些）。
		// 用来区分"部分 Unit 失败"（可继续）与"一条都没写成"（结构性失败）——见 ⑤ 之后的判断。
		var unitsWritten = 0;
		// 材质总账（见 VpkMaterialGap 的注释）：由 ResolveAndEmitMaterials 填。
		VpkMaterialGap? materialGap = null;
		// 源侧声明 `$no_draw` 的材质下标（= sourceMaterialNames 的下标），由 ResolveAndEmitMaterials 填。
		var noDrawMaterialIndices = new HashSet<int>();

		// 命名空间以转换器为准（见参数注释）：转换器有它就一定用它派生，装配器必须跟着用，
		// 否则下面两处"按 id 去重"的键与真正写出的 id 不是同一个。
		idNamespace = materialConverter?.IdNamespace ?? (string.IsNullOrWhiteSpace(idNamespace) ? null : idNamespace.Trim());
		var units = new List<VpkUnitOutcome>();
		var session = new CanonicalPatchSession();
		var forbidden = new HashSet<string>(forbiddenUnitIds ?? [], StringComparer.OrdinalIgnoreCase);

		var materialSession = new CanonicalPatchSession();
		// 材质预设：一个预设一个 session（见参数 materialPresets）。单族模型时这里是空的，
		// 走上面那条 `materialSession` 的老路 —— 老包的行为逐字节不变。
		var presetSessions = new List<(MaterialPreset Preset, CanonicalPatchSession Session)>();		var materialCount = 0;
		var textureCount = 0;
		var materialOutcomes = new List<VpkMaterialOutcome>();
		var textureOutcomes = new List<VpkTextureOutcome>();
		var addedMaterialIds = new HashSet<ulong>();
		var addedTextureIds = new HashSet<ulong>();
		var textureSourcesById = new Dictionary<ulong, string>();
		// 同一张"不属于本 patch"的贴图会被多个材质引用（`shinano_face` 被两个材质用），
		// 逐次记一行会把对照表刷成重复项。按名字去重，只留第一条。
		var reportedForeignTextures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		// 源材质下标 → 材质 id。Unit 的作者要靠它把每一段指向正确的材质。
		var materialIdsBySourceMaterial = new Dictionary<int, ulong>();

		// 材质预设：**只在没有 Unit 时生效**。
		//
		// 理由：预设是"这个材质 VPK 属于某个模型、那个模型声明了几套配色"。带 .mdl 的包走的是
		// 模型那条链（Unit + 零材质），它的材质来自别的 VPK，不该在这里拆；真混装时按老路走，
		// 并在报告里说清楚（见下面 warnings）。
		if (materialConverter is not null && materialPresets is { Count: > 0 } && plans.Count == 0)
			ResolveAndEmitPresets();
		else if (materialConverter is not null && materialPresets is { Count: > 0 })
			warnings.Add(
				$"这个包里有 .mdl，所以材质预设（{materialPresets.Count} 套）没有拆成多个 patch —— "
				+ "预设按「材质 VPK + 模型 VPK」分工，模型包只出 Unit。");
		else if (materialConverter is not null && (materialScope is not null || sourceMaterialNames is not null))
			ResolveAndEmitMaterials();

		// 眼球：把 UV 按 `$iris` 的平面投影重算一遍（见 EyeUv）。
		//
		// 必须在写几何之前、且在材质解析之后：判据是"这个材质的颜色来自 `$iris`"，
		// 那要求读 VMT 并量出贴图里画着眼睛的那块矩形——也就是 ResolveAndEmitMaterials
		// 手上那批 VMT。漏掉这一步的表现是"眼球不是没有材质，而是整颗只剩一个像素的颜色"。
		if (materialConverter is not null && geometry is not null && sourceMaterialNames is not null)
		{
			var (reprojected, eyeNotes) = EyeUv.Reproject(
				geometry, sourceMaterialNames, materialConverter.ResolveEyeColorSource, eyeFrame);
			geometry = reprojected;
			warnings.AddRange(eyeNotes);
		}

		// 镂空 → 几何（`--cutout-geometry`）**不在这里做**。
		//
		// `plans` 与分段是 CLI 侧基于**原始几何**算好的，按下标引用三角形；在装配器里裁会让
		// 那些下标失效（实测 KeyNotFoundException: 116519 / 142752 …）。裁剪点在
		// `CliApplication` 里、`SourceSegmentation.Split` 之前，见那边的注释。
		//
		// 这个参数先留空：等真有第二个调用方需要"局部分段后裁剪"时再接线。
		_ = cutoutGeometryMaterials;
		// 源侧写着 `$no_draw` 的部件：**连几何一起不写**。
		//
		// 源侧语义就是"这块不画"，最常用的场合是**网格变体选择**：P1/P2/P3 三套衣服全部烘在
		// 同一个模型里，靠"哪几个材质声明 $no_draw"决定当前显示哪一套。
		// 以前我们在 HD2 里把它当"无等价物"只跳过材质、三角形照写 → 那些 section 指向一个谁都
		// 没有的材质 id → 上机紫块（实测「少女前线2 夏安」49 个材质里有 24 个是这种）。
		// 正确做法：这些三角形不写进 patch——既忠实于源侧，也不会留下没人认领的 section。
		var effectivePlans = FilterNoDrawPlans(plans, geometry, noDrawMaterialIndices, warnings);

		// 与 CustomModelConversionService 同构：一个随机块 + 递增，保证同批产物不撞号。
		// 给了 `unitIdSeed` 就用它 —— 用来**原地替换**一个已经登记过的包：
		// unit id 保持不变，工作区里的映射就不用重做，改动只剩"几何变了"这一个变量。
		var seed = unitIdSeed ?? (BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8)) & 0x7fffffffffff0000UL);
		var index = 1UL;
		// 素体只由一个模型构成。本体部位要按目标原生行声明（见 VpkRegistryPiece 的说明），
		// 配件才用 Any。层号按槽位递增：本体占 0，配件从 1 起。
		var layerBySlot = new Dictionary<uint, uint>();

		// ① 逐 Unit 里"便宜且必须有顺序"的部分先串行算掉：unit id 的分配顺序决定产物可复现，
		//    配件层号也依赖遍历顺序。把它们塞进并行区只会把顺序搞乱，而它们本身不花时间。
		var unitIds = new string[effectivePlans.Count];
		var slots = new uint[effectivePlans.Count];
		var registryPiecesByPlan = new IReadOnlyList<VpkRegistryPiece>[effectivePlans.Count];
		var customizations = new UnitCustomizationInfo[effectivePlans.Count];
		for (var planIndex = 0; planIndex < effectivePlans.Count; planIndex++)
		{
			cancellationToken.ThrowIfCancellationRequested();
			var plan = effectivePlans[planIndex];
			// 给了 Identity 就用目标护甲自己的 Unit id：这条 Unit 会直接顶替那个槽位，
			// 用生成出来的 id 会让"内容说 Any、占位说 Slim"这种自相矛盾的产物成立。
			var unitId = plan.Identity?.UnitId;
			if (string.IsNullOrWhiteSpace(unitId))
			{
				unitId = (seed + index).ToString("x16");
				index++;
				while (forbidden.Contains(unitId))
				{
					unitId = (seed + index).ToString("x16");
					index++;
				}
			}
			else
			{
				unitId = unitId.Trim().ToLowerInvariant();
			}

			forbidden.Add(unitId);
			unitIds[planIndex] = unitId;

			var slot = plan.Group.Region.Slot();
			slots[planIndex] = slot;
			// 判据是**槽位**不是区域：头盔槽（slot 0）没有身形变体，注册表只接受 body=Any。
			// 以前按 `Region == Head` 判断，别的区域一旦也落到 slot 0 就会写成 body 0/1 两条，
			// 读取注册表时整份失败（实测 11 条全是 slot=0、body 混着 0/1/3）。
			if (slot == 0)
			{
				layerBySlot[slot] = 1;
				registryPiecesByPlan[planIndex] = [new VpkRegistryPiece(3, slot, 0, false)];
			}
			else if (plan.Group.Kind == MeshGroupKind.BodyPart)
			{
				layerBySlot[slot] = 1;
				// 本体：目标原生行是 body=0（Stocky）与 body=1（Slim）两行，
				// 必须各出一条才能命中真正的 Piece 模板。
				registryPiecesByPlan[planIndex] = [new VpkRegistryPiece(0, slot, 0, true), new VpkRegistryPiece(1, slot, 0, true)];
			}
			else
			{
				var layer = layerBySlot.GetValueOrDefault(slot, 1u);
				layerBySlot[slot] = layer + 1;
				registryPiecesByPlan[planIndex] = [new VpkRegistryPiece(3, slot, layer, false)];
			}

			// 默认是"自定义素体"形态：身形 Any、槽位/层来自计划、重量沿用外壳护甲。
			// 钉了 Identity 时整套换成目标护甲那一行的真实值——四个字段必须**一起**换，
			// 只换 id 不换身形就会留下"占 Slim 的槽、自称 Any"的 Unit。
			customizations[planIndex] = plan.Identity is { } identity
				? new UnitCustomizationInfo(
					identity.BodyTypeName,
					identity.SlotName,
					identity.WeightName,
					identity.PieceTypeName)
				: new UnitCustomizationInfo(
					"HelldiverCustomizationBodyType_Any",
					$"HelldiverCustomizationSlot_{plan.SlotName}",
					plan.Donor.Model.CustomizationInfo.Weight,
					$"HelldiverCustomizationPieceType_{plan.PieceTypeName}");
		}

		// ①a' 头身合并：把头的注册件从「头盔槽 / 层 0」挪到胸部的第一个空层（不会改任何 patch 字节，
		// 只改注册表条目）。要在候选构造之前做，后面的 Unit 注册与 sections 都读这份 pieces。
		if (mergeHeadIntoTorso)
			MergeHeadIntoTorso(effectivePlans, registryPiecesByPlan);

		// ①b 把 jiggle 骨的**合成节点**追加进 TransformInfo（必须在建网格之前）。
		// 网格是按 `NameHashes[目标骨下标]` 取哈希的：合成骨不进表，那条路径就会拿到越界下标，
		// 表现是"骨哈希 … 不在外壳扩展后的 TransformInfo 里"。追加只影响末尾，原生下标一个不动。
		//
		// ⚠️ 这里追加的是**全量**（网格构建要用它把"合成骨下标"换成骨名哈希），
		// 但**每个 unit 最终带进产物的只有它自己蒙到的那部分** —— 见下面的 ①c。
		var extras = retarget?.ExtraBones;
		// ⚠️ `avatarTransformInfo` 可以为 null（纯材质 patch 没有 Unit 计划，装配器约定允许传 null，
		// 见 `UnitTransformInfoAppender.Append` 的"null 进 null 出"）。这里必须容忍它：
		// 无条件取 `.Matrices` 会让"只含材质/贴图的 VPK"整批挂在 NullReferenceException 上。
		var extraBaseCount = avatarTransformInfo?.Matrices.Count ?? 0;
		var transformInfo = UnitTransformInfoAppender.Append(avatarTransformInfo, extras);
		if (transformInfo is not null && extras is { Count: > 0 })
		{
			// 转换时就把"locals ↔ world 自洽"这条不变量钉住：
			// 不一致时游戏不报错，只会把那些骨上的网格拉长 1~3 米（2026-10-31 实机踩过）。
			UnitTransformInfoAppender.AssertLocalAndWorldAgree(transformInfo, extraBaseCount);
		}

		// ② 逐 Unit 的"重活"并行：建网格 + 写 Unit 互不相干（输入只读、产物各归各的数组）。
		//    实测一份 42 万顶点的模型，7 个 Unit 串行 18.3 s，并行之后约 3 s。
		var meshes = new RetargetedMesh[effectivePlans.Count];
		var authoredUnits = new UnitAuthorResult[effectivePlans.Count];
		// 逐件的物理骨数（= 它真正带进产物的合成骨根数；没有物理骨时为 null）。
		var extraBonesByPlan = new int?[effectivePlans.Count];
		// 切分失败（退回全量）的逐件原因，收口时并进 warnings。
		var subsetNotes = new string?[effectivePlans.Count];
		// UV 整格归位的逐件说明（见 UvTileNormalizer），收口时按计划顺序并进 warnings。
		var uvTileNotes = new string?[effectivePlans.Count];
		// 裙摆离体清空的偏移量（米）。0 = 关（默认）。用环境变量而不是设置项，
		// 是因为这是**实验性几何改动**：只影响转换那一刻，改一次重转一次，不需要进产品界面。
		var skirtClearanceAmount = ResolveSkirtClearance();
		var pelvis = skirtClearanceAmount > 0 ? FindPelvis(transformInfo) : null;
		if (skirtClearanceAmount > 0 && pelvis is null)
		{
			diagnostics.Add("裙摆离体清空：没能从 TransformInfo 里找到 hips，本次跳过（不做任何偏移）。");
			skirtClearanceAmount = 0;
		}
		// UV 整格归位的退路（同样走环境变量）：这一处理默认生效、会改变全部输出的顶点表，
		// 而它要修的"越界 UV 让面消失"机制本身还没查证 ⇒ 必须能就地关掉做 A/B。
		var uvTileDisabled = ResolveUvTileDisabled();
		var unitsDone = 0;
		Parallel.For(0, effectivePlans.Count, VpkParallel.Options, planIndex =>
		{
			var plan = effectivePlans[planIndex];
			var mesh = RetargetedMeshBuilder.Build(
				plan.Group, geometry!, retarget!, transformInfo!, variantByTriangle, defaultOffVariants);
			// 裙摆离体清空（默认关）。见 SkirtClearance：那片布 64% 刚性蒙在 hips 上，
			// 运行时没有任何杠杆能推动它，只能在几何上把它偏出来。
			if (skirtClearanceAmount > 0)
				mesh = SkirtClearance.Apply(mesh, sourceMaterialNames, pelvis!.Value, skirtClearanceAmount);
			// UV 整格归位（见 UvTileNormalizer）：源侧把镜像那半边 UV 挪到 1..2 那一格，
			// HD2 里那些面会整片不显示（实测某模型一侧袖子整只消失）。按三角形平移整数格，wrap 采样下结果不变。
			// `HD2_NO_UV_TILE=1` 整体跳过（退路）：生效机制还没查证，且这是影响全部输出拓扑的默认生效处理。
			if (!uvTileDisabled)
			{
				var uvTiles = UvTileNormalizer.Apply(mesh);
				mesh = uvTiles.Mesh;
				if (uvTiles.ShiftedTriangles > 0)
					uvTileNotes[planIndex] = $"{plan.Group.Name}：{uvTiles.ShiftedTriangles} 个三角形的 UV 不在 0..1 那一格"
						+ $"（源侧整格平移过），已按整数格平移回来"
						+ (uvTiles.DuplicatedVertices > 0 ? $"，为此复制了 {uvTiles.DuplicatedVertices} 个接缝顶点" : string.Empty)
						+ "。不归位的话这些面在游戏里可能不显示（实测 U 出格的面会整片消失）。";
			}
			// ⚠️ **每份一个作者对象。** UnitAuthor 内部持有几个 Canonical* 编译器实例，
			// 它们没有跨调用状态，但共用一个实例就等于把"它们确实无状态"变成并行正确性的前提。
			// 多造几个小对象比赌这一条便宜得多。
			//
			// ①c **每件只带自己蒙到的物理骨。** 分段模型的每个 unit 都带一份整套 <c>source_extra_*</c>，
			// 运行时又是逐 unit 逐链驱动的 ⇒ 不裁的话"7 件 × 39 条链 = 273 链/玩家"，其中大部分骨上
			// 根本没有几何（实测 Lunalice 就是这样，见 docs/agent/physbone-per-unit-rig-for-converter.md）。
			// 判据来自**刚建好的这份网格**的顶点影响（骨名哈希），是精确答案，不是按材质名猜的。
			var unitTransformInfo = transformInfo!;
			if (extras is { Count: > 0 })
			{
				var selection = ExtraBoneSubset.Select(extras, extraBaseCount, mesh);
				unitTransformInfo = UnitTransformInfoAppender.Append(avatarTransformInfo, selection.Extras)!;
				// 裁完再多验一次：父下标被重映射过，locals ↔ world 这条不变量要重新钉。
				UnitTransformInfoAppender.AssertLocalAndWorldAgree(unitTransformInfo, extraBaseCount);
				extraBonesByPlan[planIndex] = selection.Extras.Count;
				subsetNotes[planIndex] = selection.Warning;
			}

			var unitAuthor = new UnitAuthor();
			var authored = unitAuthor.Author(new UnitAuthorRequest(
				plan.Donor.Model, plan.Donor.TocData, unitTransformInfo, mesh, customizations[planIndex],
				plan.Donor.FileId, materialIdsBySourceMaterial));
			meshes[planIndex] = mesh;
			authoredUnits[planIndex] = authored;
			onProgress?.Invoke("units", Interlocked.Increment(ref unitsDone), effectivePlans.Count);
		});

		// ③ 按计划顺序收口：诊断、产物记录、session 条目都要保持顺序（重跑要逐字节可复现）。
		for (var planIndex = 0; planIndex < effectivePlans.Count; planIndex++)
		{
			var plan = effectivePlans[planIndex];
			var unitId = unitIds[planIndex];
			var mesh = meshes[planIndex];
			var authored = authoredUnits[planIndex];
			var slot = slots[planIndex];

			units.Add(new VpkUnitOutcome(
				plan.Group.Name, unitId, plan.Group.Region, slot, registryPiecesByPlan[planIndex],
				mesh.VertexCount, mesh.TriangleCount,
				authored.TocData?.Length ?? 0, authored.GpuData?.Length ?? 0, authored.Diagnostics)
			{
				SectionSources = BuildSectionSources(mesh, sourceMaterialNames, materialIdsBySourceMaterial),
				ExtraBoneCount = extraBonesByPlan[planIndex],
			});
			if (subsetNotes[planIndex] is { } subsetNote)
				warnings.Add($"{plan.Group.Name} 没能按件裁物理骨，退回全量：{subsetNote}");
			if (uvTileNotes[planIndex] is { } uvTileNote)
				warnings.Add(uvTileNote);

			if (!authored.IsValid)
			{
				diagnostics.Add($"{plan.Group.Name} 写 Unit 失败：{string.Join("；", authored.Diagnostics.Take(3))}");
				continue;
			}

			session.AddEntry(new CanonicalPatchSessionEntry(
				new AssetKey(PatchUnitMeshReader.UnitTypeId, ulong.Parse(unitId, System.Globalization.NumberStyles.HexNumber)),
				CanonicalPatchEntryOwnership.TargetOutput,
				authored.TocData!,
				authored.GpuData!,
				[],
				plan.Donor.Unknown1,
				plan.Donor.Unknown2,
				plan.Donor.Unknown3,
				plan.Donor.Unknown4));
			unitsWritten++;
		}

		// **失败粒度：一条 Unit 写不出来，不该把整个 patch 弄没。**
		//
		// 原来只要 `diagnostics` 非空就 `return null`，于是"某个部件的顶点有问题"会让
		// **整份 patch 消失**——用户看到的是"这个 VPK 里没有能用的资源"，
		// 而真实原因可能只是其中一个 Unit 的法线是零向量（实测 `影鸢女武神shinano`）。
		// 那一次排查里，这句话把用户和排查者一起带偏了方向。
		//
		// 现在分成两档：
		//   · 一条 Unit 都没写出来 ⇒ 仍然整体失败（没有 patch 可交，这是结构性失败）；
		//   · 部分写成 ⇒ 写出来，把失败的那些**逐条**报成警告。
		// 后者在游戏里表现为"那些部件退回外壳护甲的外观"，比"整件角色都不对"好得多，
		// 而且报告里能直接看到是哪几个部件。
		if (diagnostics.Count != 0 && unitsWritten == 0)
			return new(null, units, diagnostics);

		if (diagnostics.Count != 0)
		{
			warnings.Add(
				$"{diagnostics.Count} 个部件没能写出来（{string.Join("；", diagnostics.Take(3))}"
				+ (diagnostics.Count > 3 ? "…" : string.Empty)
				+ $")；其余 {unitsWritten} 个部件与全部材质仍然写进本 patch —— "
				+ "这些部件在游戏里会退回外壳护甲的外观，请结合上面的诊断确认原因是几何问题还是材质问题。");
		}

		string? tocPath = null;
		if (session.Entries.Count != 0)
		{
			session.Finalize(CanonicalDependencyClosureValidation.Valid);
			var written = await new CanonicalPatchWriter()
				.WriteAsync(session, outputDirectory, patchFileName!, headerTemplateTocData, overwriteExisting: true, cancellationToken)
				.ConfigureAwait(false);
			tocPath = written.TocFilePath;
		}

		// 材质包写进**另一个** patch 文件（同一个存档的下一个 patch 序号）。
		//
		// 有材质预设时是**一组**文件：第 0 个（基底）沿用原来的名字，第 k 个把 patch 序号加 k。
		// 名字必须确定（族顺序 = mdl 里的顺序），否则重构建会重排选项、把用户设的顺序接错行。
		var materialPackPaths = new List<string>();
		var packBaseName = materialPackFileName
			?? (patchFileName is null ? "9ba626afa44a3aa3.patch_0" : NextPatchIndexName(patchFileName));

		if (presetSessions.Count != 0)
		{
			for (var presetIndex = 0; presetIndex < presetSessions.Count; presetIndex++)
			{
				var (_, presetSession) = presetSessions[presetIndex];
				if (presetSession.Entries.Count == 0)
					continue;

				presetSession.Finalize(CanonicalDependencyClosureValidation.Valid);
				var written = await new CanonicalPatchWriter()
					.WriteAsync(
						presetSession,
						outputDirectory,
						ShiftPatchIndex(packBaseName, presetIndex),
						headerTemplateTocData,
						overwriteExisting: true,
						cancellationToken)
					.ConfigureAwait(false);
				materialPackPaths.Add(written.TocFilePath);
			}
		}
		else if (materialSession.Entries.Count != 0)
		{
			materialSession.Finalize(CanonicalDependencyClosureValidation.Valid);
			var packWritten = await new CanonicalPatchWriter()
				.WriteAsync(materialSession, outputDirectory, packBaseName, headerTemplateTocData, overwriteExisting: true, cancellationToken)
				.ConfigureAwait(false);
			materialPackPaths.Add(packWritten.TocFilePath);
		}

		if (materialScope is not null && materialConverter is not null)
			ReportSkippedTextures();

		return new(tocPath, units, [])
		{
			ModelKey = modelKey,
			MaterialPackPaths = materialPackPaths,
			MaterialCount = materialCount,
			TextureCount = textureCount,
			Materials = materialOutcomes,
			Textures = textureOutcomes,
			Warnings = warnings,
			Skipped = skipped,
			MaterialGap = materialGap,
		};

		// ── 局部函数：材质预设 ────────────────────────────────────────────────
		//
		// 一个预设一个 patch。**第 0 个是基底**（装全部槽位材质），其余只装本族换掉的槽。
		//
		// 为什么变体只装"换掉的槽"而不是自洽的一整套：
		//   · 源侧语义就是这样 —— `m_nSkin = f` 时，本族没动的槽**仍然用第 0 族那份材质**
		//     （实测樱羽艾玛 family 3 保留 origin 的 `TAC 3` 与表情图）；
		//   · 自洽会让"只换一个槽"的族白背整套材质。实测恋星milfy 有 10 族、每族只换 1~5 个槽，
		//     自洽写法要写 10 份近乎相同的包（材质包本身 150 MB）；
		//   · 代价是变体 patch 依赖基底 patch —— 部署侧必须保证基底恒装
		//     （见 SectionalPatchGroupEntry.Required / OverwriteMaterializer）。
		void ResolveAndEmitPresets()
		{
			var converter = materialConverter!;
			var presets = materialPresets!;
			var total = presets.Sum(preset => preset.Slots.Count);
			var done = 0;
			var noDraw = new List<string>();
			var missing = new List<string>();
			var baseRequired = 0;
			var baseResolved = 0;

			foreach (var preset in presets)
			{
				var presetSession = new CanonicalPatchSession();
				// **材质去重必须按 session 算。** 同一套预设的每个槽位名字相同（`type` / `body`…），
				// 用全局集合会让第 1 个预设之后的材质全被当成"写过了"而静默丢掉 ——
				// 那正好是这次要修的那类 bug。
				var presetMaterialIds = new HashSet<ulong>();
				var presetTextureIds = new HashSet<ulong>();
				var isBase = preset.Index == presets[0].Index;

				foreach (var slot in preset.Slots)
				{
					var output = converter.Convert(slot.SourceMaterial, identityName: slot.SlotMaterial);
					done++;
					onProgress?.Invoke("materials", done, total);

					if (output.IsSkipped)
					{
						// 源侧写着 `$no_draw`：这一族的这个槽就是不显示。单列，不进警告。
						skipped.Add($"{slot.SlotMaterial}（预设 {preset.Index}）：源材质声明 $no_draw，跳过");
						noDraw.Add(slot.SlotMaterial);
						continue;
					}

					if (!output.IsValid || output.Material is null)
					{
						var reason = string.Join("；", output.Diagnostics);
						warnings.Add(
							$"预设 {DescribePreset(preset)} 的槽 {slot.Slot}（{slot.SlotMaterial} ← {slot.SourceMaterial}）"
							+ $"合成失败：{reason}");
						missing.Add(slot.SlotMaterial);
						continue;
					}

					foreach (var notice in output.Notices)
						warnings.Add(notice);

					var material = output.Material;
					if (presetMaterialIds.Add(material.Id))
					{
						presetSession.AddEntry(new CanonicalPatchSessionEntry(
							new AssetKey(MaterialDependencyResolver.MaterialTypeId, material.Id),
							CanonicalPatchEntryOwnership.TargetOutput,
							material.TocData,
							[],
							[],
							0, 0, 0, 0));
						materialCount++;
					}

					addedMaterialIds.Add(material.Id);
					foreach (var texture in output.Textures)
						TryEmitTexture(texture, presetSession, presetTextureIds);

					materialOutcomes.Add(new VpkMaterialOutcome(
						-1,
						slot.SourceMaterial,
						material.Id,
						material.TemplateName,
						material.BaseTexture,
						null)
					{
						// 基底的每个槽都算"落地"；变体只报它换掉的槽（其余在基底里）。
						Emitted = presetMaterialIds.Contains(material.Id),
						PresetIndex = preset.Index,
						PresetName = preset.Name,
					});

					if (isBase)
					{
						baseRequired++;
						baseResolved++;
					}
				}

				if (isBase)
					baseRequired = preset.Slots.Count;

				presetSessions.Add((preset, presetSession));
			}

			// 总账：以**基底**为准（它就是"模型要多少材质"的答案），与单族路径同一套口径。
			materialGap = new VpkMaterialGap(
				RequiredCount: baseRequired,
				ResolvedCount: baseResolved,
				NoDraw: noDraw,
				Missing: missing,
				Fallback: []);

			if (presets.Count > 1)
			{
				warnings.Add(
					$"这个包带 {presets.Count} 套材质预设（mdl skin family）："
					+ string.Join("、", presets.Select(preset => DescribePreset(preset)))
					+ $"。已拆成 {presets.Count} 个材质 patch —— 第 0 个是基底（装全部槽位），其余只装本族换掉的槽，"
					+ "所以**基底必须一直启用**，否则没被换到的部件会缺材质。");
			}
		}

		string DescribePreset(MaterialPreset preset)
			=> string.IsNullOrWhiteSpace(preset.Name)
				? $"预设 {preset.Index}"
				: $"预设 {preset.Index}（{preset.Name}）";

		// ── 局部函数：材质与贴图的解析与写出 ──────────────────────────────────
		//
		// 拆成四步是刻意的，因为"知道 id"与"写出资源"是两件事：
		//   ① 决定要解析哪些材质名（模型用到的 ∪ 本 VPK 自己带的）
		//   ② 解析：属于本 patch 的走完整 Convert（要贴图字节），不属于的只取 id（不编码）
		//   ③ 写出材质 + 它带出来的贴图，按"本 VPK 是否提供这张贴图"过滤
		//   ④ 纯贴图包补上本 VPK 自己带的贴图（没有 VMT 可问，只能全写）
		void ResolveAndEmitMaterials()
		{
			var converter = materialConverter!;
			var scope = materialScope;

			// ① 要解析的材质名。**去重**：`MaterialPaths` 里同名材质会出现多次。
			var stems = new List<string>();
			var seenStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			// 模型真正引用到的那些（= "必须落地"的集合），用来算材质总账。
			var requiredStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (sourceMaterialNames is not null)
			{
				foreach (var materialIndex in UsedMaterialIndices(plans, geometry!))
				{
					if (materialIndex < 0 || materialIndex >= sourceMaterialNames.Count)
						continue;
					var stem = StemOf(sourceMaterialNames[materialIndex]);
					requiredStems.Add(stem);
					if (seenStems.Add(stem))
						stems.Add(stem);
				}
			}

			if (scope is not null)
			{
				foreach (var stem in scope.OwnedVmtNames.Order(StringComparer.OrdinalIgnoreCase))
				{
					if (seenStems.Add(stem))
						stems.Add(stem);
				}
			}

			// ② 解析。**这一步决定 Unit 引用哪个材质 id**，所以失败必须报出来——
			// 静默失败会让 Unit 沿用外壳护甲的材质，上机就是"形状对、贴图是别人的"。
			//
			// ⚠️ 但**不中止**：一百个材质里坏两个，正确的反应是把包写出来、把问题喊出来。
			// 中止只会让人连"哪几个坏了"都看不到。
			var idByStem = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
			var identityByStem = new Dictionary<string, MaterialIdentity>(StringComparer.OrdinalIgnoreCase);
			var productByStem = new Dictionary<string, MaterialSynthesisResult>(StringComparer.OrdinalIgnoreCase);
			// 每个没落地的材质名 → 理由（用来把 $no_draw 和真缺失分开）。
			var skipReasonByStem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

			// ⚠️ **这一段必须并行。** 每个材质背后是 texconv 的进程调用（解成 RGBA 量 alpha、编成 BC7），
			// 单张 4K 图约 3 s；串行时几十个材质就是一两分钟，而它们彼此完全独立。
			// 实测 4K 材质包 141 s 里有 132 s 花在这条链上。
			//
			// 结果按**下标**收集、按**原顺序**收口：skipped / warnings 的次序属于可复现产物的一部分
			// （报告逐条打印给人看），并行只允许影响"谁先算完"，不允许影响"报告怎么写"。
			var ownedByStem = new bool[stems.Count];
			for (var stemIndex = 0; stemIndex < stems.Count; stemIndex++)
				ownedByStem[stemIndex] = scope is null || scope.OwnsVmt(stems[stemIndex]);

			var synthesizedByStem = new MaterialSynthesisResult?[stems.Count];
			var reportByStem = new MaterialResolveReport?[stems.Count];
			var materialsDone = 0;
			Parallel.For(0, stems.Count, VpkParallel.Options, stemIndex =>
			{
				// 诊断：**把完整异常打到 stderr**。
				//
				// 2026-11-14：B3 的转换抛 `IndexOutOfRangeException`，而 CLI 只把摘要写进 JSON 的
				// `failures`（"Index was outside the bounds of the array. @ ThrowHelpers…"），
				// 没有堆栈 ⇒ 只能靠猜。整份 B3 patch 因此没产出，它独有的 `mat_pearl_legring`
				// 成了悬空引用（游戏里是品红）。这行在所有 `mod rebuild` 里都沉默，
				// 只有直连 `vpk2patch` 跑才会出现在 stderr 上 —— 正是排查时需要的。
				try
				{
					if (ownedByStem[stemIndex])
						synthesizedByStem[stemIndex] = converter.Convert(stems[stemIndex]);
					else
						reportByStem[stemIndex] = converter.Resolve(stems[stemIndex]);
				}
				catch (Exception conversionFailure)
				{
					Console.Error.WriteLine(
						$"[材质转换失败] {stems[stemIndex]} :: {conversionFailure}");
					throw;
				}

				onProgress?.Invoke("materials", Interlocked.Increment(ref materialsDone), stems.Count);
			});

			for (var stemIndex = 0; stemIndex < stems.Count; stemIndex++)
			{
				var stem = stems[stemIndex];
				if (ownedByStem[stemIndex])
				{
					var synthesized = synthesizedByStem[stemIndex]!;
					if (synthesized.IsSkipped)
					{
						// 源侧自己写着"别画"，不是问题——单列，别混进警告。
						skipped.Add(synthesized.SkipReason!);
						skipReasonByStem[stem] = synthesized.SkipReason!;
						continue;
					}

					if (!synthesized.IsValid || synthesized.Material is null)
					{
						// ⚠️ `$no_draw` 且**一张底色都没有**的材质会走到这里（`show` 下它不再被跳过）：
						// 源侧本来就规定"这块不画"，也没有任何贴图可画——**没有东西可产出**。
						// 需要它的那个 patch（模型）会把它做成"不显示"材质（见 ②.6），
						// 所以这里不该报"合成失败"：那不是缺陷，是源侧的意思。
						if (DeclaresNoDraw(stem))
						{
							skipped.Add($"{stem}：源材质声明 $no_draw 且没有任何底色贴图 —— 源侧不绘制，本包不产出材质");
							skipReasonByStem[stem] = "$no_draw";
							continue;
						}

						warnings.Add($"源材质 {stem} 合成失败：{string.Join("；", synthesized.Diagnostics)}");
						skipReasonByStem[stem] = string.Join("；", synthesized.Diagnostics);
						continue;
					}

					// 降级提示（材质造出来了，但有东西表达不了）：进警告，不算失败。
					// 单独走一条是因为"做成了但不忠实"和"没做成"混在一起，会让人分不清
					// 到底该不该重新导——而这两件事的处理方式完全不同。
					foreach (var notice in synthesized.Notices)
						warnings.Add(notice);

					idByStem[stem] = synthesized.Material.Id;
					productByStem[stem] = synthesized;
				}
				else
				{
					var report = reportByStem[stemIndex]!;
					switch (report.Outcome)
					{
						case MaterialResolveOutcome.Resolved:
							idByStem[stem] = report.Identity!.Id;
							identityByStem[stem] = report.Identity!;
							break;
						case MaterialResolveOutcome.Skipped:
							skipped.Add(report.Reason);
							skipReasonByStem[stem] = report.Reason;
							break;
						default:
							// 这个材质不属于本 patch，但 Unit 要靠它的 id。解析不出来 = 那一段会
							// 退回外壳护甲的材质，上机表现为"某处贴图是原版护甲的"。
							warnings.Add($"源材质 {stem} 解析失败（本 patch 不写它，但 Unit 需要它的 id）：{report.Reason}");
							break;
					}
				}
			}

			// ②.5 **真缺失的材质给兜底灰材质，不再删几何。**
			//
			// 场景：模型引用了某个材质，而所有来源里都没有它（源包打包缺陷，或者它引用了
			// 别的包里的材质、而那个包没一起导入）。以前的做法是把它当成"不绘制"，
			// 连三角形一起剔掉 ⇒ 那个部件**整块消失**：用户看到"缺材质/部件没了"，
			// 而报告里只有一行"某材质没落地"，两边都对不上。
			//
			// 按「不能缺失」的口径：给一块**看得见的哑光中性灰**。
			// 颜色不对是可诊断的（一眼能看出"这块没材质"），部件消失是不可诊断的。
			//
			// ⚠️ `$no_draw` **不走这条** —— 那是源侧明确要求不画，交给 FilterNoDrawPlans 剔几何。
			var fallbackStems = new List<string>();
			foreach (var required in requiredStems.Order(StringComparer.OrdinalIgnoreCase))
			{
				if (idByStem.ContainsKey(required))
					continue;   // 已经落地（真实材质或另一个包提供）

				var reason = skipReasonByStem.TryGetValue(required, out var text) ? text : string.Empty;
				if (reason.Contains("$no_draw", StringComparison.OrdinalIgnoreCase) || DeclaresNoDraw(required))
					continue;   // 源侧要求不绘制，不是缺失

				var fallback = converter.SynthesizeFallbackMaterial(required);
				if (!fallback.IsValid || fallback.Material is null)
				{
					// 兜底都造不出来（模板库缺 advanced / texconv 失败）：这时只能退回去剔几何，
					// 但必须**大声说**，否则又变成"部件悄悄不见了"。
					warnings.Add(
						$"源材质 {required} 缺失，且兜底材质也造不出来（{string.Join("；", fallback.Diagnostics)}）；"
						+ "这个部件会被移除，请在游戏里确认它是不是本来就不该显示。");
					continue;
				}

				idByStem[required] = fallback.Material.Id;
				productByStem[required] = fallback;
				fallbackStems.Add(required);
				foreach (var notice in fallback.Notices)
					warnings.Add(notice);
			}

			// ②.6 `$no_draw`：**保留几何**，材质做成"整段被裁掉"。
			//
			// 老做法是"连三角形一起剔掉"（见 FilterNoDrawPlans）。它忠实于源侧，但不可逆：
			// 数据一旦不在 patch 里，导入之后只能改包重导才能找回来。
			// 实测 L4D2 2829646325（Coach-Ayame）的 cat / facial / basebody2 三份 VMT 都是这种桩，
			// 合计 6,598 个三角形整块消失，而包里三张对应贴图都在。
			//
			// 默认（NoDrawPolicy.Hide）走这条：看得见的东西不变，但几何/材质/段都在 patch 里。
			//
			// ⚠️ **`show` 也要走一遍（只是通常什么都不做）。** 它兜的是"想显示却显示不出来"的那种：
			// 源侧只写了 `$no_draw`、**一张底色都不给**，于是 `converter` 那边必然合成失败。
			// 失败之后如果什么都不写，Unit 仍然引用这个 id ⇒ 游戏里是**纯洋红**（引擎的缺失材质色）。
			// 实测 恋星milfy 的 `face_transparent`（眼球/睫毛叠层，6924 面，只有 `$no_draw` +
			// 把 alpha 归零的 proxy）：脸上那几道洋红"眉毛"就是它露出脸皮的那几条。
			// `show` 之后凡是**已经解析出材质**的都会被上面那句 `idByStem.ContainsKey` 跳过，
			// 所以这里只会捡起真正没有外观可画的那几个。
			var invisibleStems = new List<string>();
			if (noDrawPolicy != NoDrawPolicy.Drop)
			{
				foreach (var required in requiredStems.Order(StringComparer.OrdinalIgnoreCase))
				{
					if (idByStem.ContainsKey(required))
						continue;
					var reason = skipReasonByStem.TryGetValue(required, out var text) ? text : string.Empty;
					if (!reason.Contains("$no_draw", StringComparison.OrdinalIgnoreCase) && !DeclaresNoDraw(required))
						continue;

					var invisible = converter.SynthesizeNoDrawMaterial(required, noDrawPolicy);
					if (!invisible.IsValid || invisible.Material is null)
					{
						warnings.Add(
							$"源材质 {required} 声明 $no_draw，但「不显示」材质也造不出来"
							+ $"（{string.Join("；", invisible.Diagnostics)}）；这块会被移除。");
						continue;
					}

					idByStem[required] = invisible.Material.Id;
					productByStem[required] = invisible;
					invisibleStems.Add(required);
					foreach (var notice in invisible.Notices)
						warnings.Add(notice);
				}

				// 这些材质不再算"跳过"：它们有材质、有几何，只是画面上看不见。
				// 两份都报会让报告自相矛盾（"跳过 cat" + "cat 已做成不显示材质"）。
				if (invisibleStems.Count != 0)
				{
					skipped.RemoveAll(line => invisibleStems.Exists(stem =>
						line.StartsWith(stem + "：", StringComparison.OrdinalIgnoreCase)));

					// ② 那条"本 patch 不写它，但 Unit 需要它的 id"也是**当时**的事实：
					// 现在它有了材质（不显示的），再留着就是自相矛盾的报告。
					warnings.RemoveAll(line => invisibleStems.Exists(stem =>
						line.StartsWith($"源材质 {stem} 解析失败", StringComparison.OrdinalIgnoreCase)));
				}
			}

			// 把 id 分派回源材质下标（Unit 作者按下标取）。
			if (sourceMaterialNames is not null)
			{
				foreach (var materialIndex in UsedMaterialIndices(plans, geometry!))
				{
					if (materialIndex < 0 || materialIndex >= sourceMaterialNames.Count)
						continue;
					if (idByStem.TryGetValue(StemOf(sourceMaterialNames[materialIndex]), out var materialId))
						materialIdsBySourceMaterial[materialIndex] = materialId;
				}
			}

			// ③ 写出。按 id 去重：`MaterialPaths` 里同名材质出现多次，
			// 而容器层对 `(type_id, file_id)` 重复是**直接抛错**的（`hd2_patchw.py:159-163`）。
			foreach (var stem in stems)
			{
				if (!productByStem.TryGetValue(stem, out var product) || product.Material is null)
					continue;
				var material = product.Material;
				if (!addedMaterialIds.Add(material.Id))
					continue;

				// 在材质包里，材质/贴图**就是**这个包提供的东西，所以是 TargetOutput 而不是依赖
				// （CanonicalPatchSession.Finalize 要求至少一条 TargetOutput）。
				materialSession.AddEntry(new CanonicalPatchSessionEntry(
					new AssetKey(MaterialDependencyResolver.MaterialTypeId, material.Id),
					CanonicalPatchEntryOwnership.TargetOutput,
					material.TocData,
					[],
					[],
					0, 0, 0, 0));
				materialCount++;

				foreach (var texture in product.Textures)
					TryEmitTexture(texture);

				// ⚠️ matcap 是唯一会**跨 VPK 读内容**的地方：`$matcaptint ≥ 0.9` 时底色 =
				// 源底色 + matcap 的面积加权平均色。那张 matcap 可能由别的 VPK 提供
				// （实测：A1 的 40 个金属装饰件都指向 C1/C2 的 `11.vtf`），
				// 于是"金色还是银色"在**转换时**就固定了，光换 patch 换不掉。
				// 不说清楚，用户会以为换个 patch 就能换颜色。
				if (scope is not null
					&& material is not null
					&& product.Identity is { } identity
					&& identity.MatcapComesFromAnotherVpk(scope.OwnsVtf))
				{
					warnings.Add(
						$"材质 {stem} 的金属观感来自 matcap「{identity.MatcapTexture}」，"
						+ $"而它由 {DescribeOrigin(identity.MatcapTexture!)} 提供——烘焙发生在转换时，"
						+ "所以这一项不能靠换 patch 改，必须换队列重新生成这个 patch。");
				}
			}

			// ④ **纯贴图包**：既不出 Unit、也没有自己的 VMT，本 VPK 带的贴图就是它的全部产出。
			//
			//    ⚠️ 两个条件缺一不可：
			//    · 只看"没有 Unit"会把 A1 那 23 张 `_n` 法线图、光照映射、matcap 全部写进包
			//      ——它们不是任何材质的底色，HD2 的模板也用不到，白白撑大几十 MB；
			//    · 只看"没有 VMT"会把模型 VPK 里那几张 vgui 面板图写进去
			//      ——契约说得很清楚：模型 patch 只有 unit，零材质零贴图。
			if (scope is not null && plans.Count == 0 && scope.OwnedVmtNames.Count == 0)
			{
				// 与 ② 同理：每张图都是一次 texconv，串行没有道理。转换并行、写出按名字顺序收口。
				var pureNames = scope.OwnedVtfNames.Order(StringComparer.OrdinalIgnoreCase).ToArray();
				var pureTextures = new SynthesizedTexture?[pureNames.Length];
				var pureFailures = new string?[pureNames.Length];
				var texturesDone = 0;
				Parallel.For(0, pureNames.Length, VpkParallel.Options, textureIndex =>
				{
					if (!addedTextureIds.Contains(Hd2AssetId.Texture(pureNames[textureIndex], idNamespace)))
					{
						if (converter.TryConvertTexture(pureNames[textureIndex], out var texture, out var failure))
							pureTextures[textureIndex] = texture;
						else
							pureFailures[textureIndex] = failure;
					}

					onProgress?.Invoke("textures", Interlocked.Increment(ref texturesDone), pureNames.Length);
				});

				for (var textureIndex = 0; textureIndex < pureNames.Length; textureIndex++)
				{
					if (pureFailures[textureIndex] is { } failure)
					{
						warnings.Add(failure);
						continue;
					}

					if (pureTextures[textureIndex] is { } texture)
						TryEmitTexture(texture);
				}
			}

			// ④.5 材质总账。**必须在 ①~④ 之后、⑤ 之前**：这时"哪些落地了、哪些没有、为什么"
			// 全都定了，而 ⑤ 只是把它们逐条翻成表。
			//
			// 这一份回答的是"上机紫块到底缺什么"，并把两类完全不同的缺口分开：
			//   · $no_draw ：源侧要求不绘制（常用来做网格变体选择）→ 该翻成 section 隐藏；
			//   · 其余     ：真解析不出来（包里没有 / 合成失败）→ 真缺失。
			var noDrawMaterials = new List<string>();
			var missingMaterials = new List<string>();
			foreach (var required in requiredStems.Order(StringComparer.OrdinalIgnoreCase))
			{
				// 做成「不显示」材质的仍然要进这份账：它有 id，但不是"看得见的材质"。
				if (idByStem.ContainsKey(required) && !invisibleStems.Contains(required)) continue;
				var reason = skipReasonByStem.TryGetValue(required, out var text) ? text : string.Empty;
				// **两类判据都要看。**
				// 转换器只在"自己解析到的那份 VMT 直接写着 $no_draw"时才给这个理由；
				// 而 `eye_l` 那类包的 VMT 先走了 include 展开、在别的地方先失败（"展开后没有底色"），
				// 于是理由里没有 $no_draw 三个字——按理由分类会把它误判成"真缺失"。
				// 这里再补一次**原始字节**检查：文件里写着 $no_draw 就是源侧要求不绘制。
				if (reason.Contains("$no_draw", StringComparison.OrdinalIgnoreCase) || DeclaresNoDraw(required))
					noDrawMaterials.Add(required);
				else
					missingMaterials.Add(required);
			}

			bool DeclaresNoDraw(string stem)
			{
				try
				{
					if (scope is null || !scope.TryReadVmt(stem, out var bytes) || bytes.Length == 0) return false;
					// ⚠️ **按 VMT 语法判，不能对原始文本 `Contains("$no_draw")`。**
					// 后者会把注释（`// $no_draw`）、以及 `$no_draw "0"`（= 关）也算成"不要画"，
					// 于是本该显示的部件被剔掉几何。`IsEnabled` 已经处理了"0/false/空值算关"。
					return VmtDocument.Parse(bytes).IsEnabled("$no_draw");
				}
				catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
				{
					return false;
				}
			}

			// 真实落地的数量**要扣掉兜底的**：兜底材质有 id、也确实写进了 patch，
			// 但它不是源侧那个材质。算进"解决"会让总账显示"全部落地"，
			// 而那恰恰是需要被看见的那一种问题（用户看到一块灰面，报告说一切正常）。
			var fallbackSet = fallbackStems.ToHashSet(StringComparer.OrdinalIgnoreCase);
			var invisibleSet = invisibleStems.ToHashSet(StringComparer.OrdinalIgnoreCase);
			materialGap = new VpkMaterialGap(
				RequiredCount: requiredStems.Count,
				ResolvedCount: requiredStems.Count(material =>
					idByStem.ContainsKey(material) && !fallbackSet.Contains(material) && !invisibleSet.Contains(material)),
				NoDraw: noDrawMaterials,
				Missing: missingMaterials,
				Fallback: fallbackStems);

			// `$no_draw` 到底怎么落地、各丢了多少面：**必须点名**。
			// 一份"少了几个材质"的总账看不出"少的是猫耳还是脸"，而这正是用户要判断的事。
			if (noDrawMaterials.Count != 0)
				warnings.Add(DescribeNoDrawParts(noDrawMaterials));

			string DescribeNoDrawParts(IReadOnlyList<string> stems)
			{
				// `show` 里"想显示却没有东西可画"的那几个（见 ②.6 的注释）：它们也在 stems 里，
				// 但落地结果是不显示，所以那句"照常显示"不能说在它们头上。
				var invisibleCount = stems.Count(stem => invisibleSet.Contains(stem));
				var byStem = new Dictionary<string, (int Triangles, SortedSet<string> Parts)>(StringComparer.OrdinalIgnoreCase);
				if (sourceMaterialNames is not null && geometry is not null)
				{
					var partsByMaterial = new Dictionary<int, SortedSet<string>>();
					foreach (var part in geometry.Parts)
					{
						var end = Math.Min(part.TriangleStart + part.TriangleCount, geometry.Triangles.Count);
						for (var triangleIndex = part.TriangleStart; triangleIndex < end; triangleIndex++)
						{
							var materialIndex = geometry.Triangles[triangleIndex].MaterialIndex;
							if (!partsByMaterial.TryGetValue(materialIndex, out var set))
								partsByMaterial[materialIndex] = set = new SortedSet<string>(StringComparer.Ordinal);
							set.Add(part.BodyPart);
						}
					}

					for (var materialIndex = 0; materialIndex < sourceMaterialNames.Count; materialIndex++)
					{
						var stem = StemOf(sourceMaterialNames[materialIndex]);
						if (!stems.Contains(stem, StringComparer.OrdinalIgnoreCase))
							continue;
						var triangles = 0;
						foreach (var triangle in geometry.Triangles)
						{
							if (triangle.MaterialIndex == materialIndex)
								triangles++;
						}
						byStem[stem] = (triangles,
							partsByMaterial.TryGetValue(materialIndex, out var parts) ? parts : []);
					}
				}

				var detail = stems
					.Order(StringComparer.OrdinalIgnoreCase)
					.Select(stem => byStem.TryGetValue(stem, out var fact) && fact.Triangles != 0
						? $"{stem} {fact.Triangles} 面（{string.Join("/", fact.Parts)}）"
						: stem);
				var head = noDrawPolicy switch
				{
					NoDrawPolicy.Drop =>
						$"{stems.Count} 个材质声明了 $no_draw，已按 `--no-draw drop` **整段剔除**"
						+ "（几何不在 patch 里，导入后无法恢复）：",
					NoDrawPolicy.Hide =>
						$"{stems.Count} 个材质声明了 $no_draw，已按 `--no-draw hide` **保留几何**、材质做成不显示"
						+ "（画面上与 L4D2 一致）：",
					// show 之下也可能有"显示不出来"的：源侧只给了 `$no_draw`、一张底色都没给。
					// 那种件没有外观可画，仍然做成不显示（做了才不会是洋红），所以这句必须分开说。
					_ => invisibleCount == 0
						? $"{stems.Count} 个材质声明了 $no_draw（源侧默认不绘制），已按默认策略**照常显示**"
							+ "（源侧只是材质层开关，网格仍在文件里；不想看就在 section 组件编辑器里关掉它）："
						: $"{stems.Count} 个材质声明了 $no_draw（源侧默认不绘制）。其中 {invisibleCount} 个"
							+ "**源侧一个底色都没给**（只有 `$no_draw` 与把 alpha 归零的 proxy）⇒ 没有外观可画，"
							+ "已做成**不显示**（不是洋红、也不是灰块）；其余按默认策略**照常显示**"
							+ "（不想看就在 section 组件编辑器里关掉它）：",
				};
				var tail = noDrawPolicy == NoDrawPolicy.Hide
					? "。要看它们：`--no-draw show` 重转一次（管理器里设环境变量 HD2_NO_DRAW=show）。"
					: "。";
				return head + string.Join("、", detail) + tail;
			}

			// **法线图：按整包统计一次。**
			//
			// 法线图过去完全没有消费者——所有材质写进 HD2 的都是平面法线（128,128,255），
			// 而 NekoToon 那套模型普遍带 ATI2N/BC5 高清法线图。现在接上了，但**接了不等于都接上**：
			// 材质包常常只带 VMT 与底色，法线图留在大模型包里；那种情况下只能退回平面法线。
			// 所以必须分两个数报，而不是一句"已接入"。
			//
			// 逐条 notice 会淹没其它警告（几乎每个材质都有 `$bumpmap`），所以只出两行。
			var normalWired = 0;
			var normalMissing = 0;
			foreach (var requiredStem in requiredStems)
			{
				switch (converter.DescribeBumpMap(requiredStem))
				{
					case NormalDelivery.Wired:
						normalWired++;
						break;
					case NormalDelivery.TextureMissing:
						normalMissing++;
						break;
				}
			}

			if (normalWired != 0)
			{
				warnings.Add(
					$"{normalWired}/{requiredStems.Count} 个材质声明了法线图（$bumpmap），已接入 HD2 的法线通道"
					+ "（RGB = 法线、A = 粗糙度）。");
			}

			if (normalMissing != 0)
			{
				warnings.Add(
					$"{normalMissing}/{requiredStems.Count} 个材质声明了法线图，但那张 .vtf 不在这次导入的来源里"
					+ "（材质包通常只带 VMT 与底色），这些材质在游戏里用平面法线，细节立体感会有损失。");
			}

			// 转换之后才知道的两类异常：gamma 被压坏后复原的、以及真的不是切线空间法线的。
			// 合成一个"已接入 N 个"会把这两类藏起来 —— 前者是救回来的，后者是丢掉的。
			var (gammaRecovered, rejectedNormals) = converter.NormalAnomalies;
			if (gammaRecovered != 0)
			{
				warnings.Add(
					$"{gammaRecovered} 张法线图是被当成「颜色」压过 gamma 的（正常的平面法线被压到 ~55），"
					+ "已按「线性→sRGB」复原后接入 HD2 的法线通道。");
			}


			if (rejectedNormals != 0)
			{
				warnings.Add(
					$"{rejectedNormals} 张声明为 $bumpmap 的图看起来不是切线空间法线"
					+ "（XY 均值远离 0，gamma 复原也救不回来），已按无起伏处理。");
			}

			// 把 `$no_draw` 的材质名翻成**材质下标**，供装配阶段丢掉对应三角形的几何。
			//
			// ⚠️ **只有 `$no_draw` 才丢几何。** 真缺失的材质已经在上面的 ②.5 拿到兜底灰材质，
			// 几何必须保留——把它们也丢掉的后果是"部件整块消失"，那正是用户报的"缺材质"里
			// 最糟糕的一种表现：既看不见东西，也没有任何线索指向"是材质缺失"。
			if (sourceMaterialNames is not null && noDrawMaterials.Count != 0 && noDrawPolicy == NoDrawPolicy.Drop)
			{
				var noDrawStems = noDrawMaterials.ToHashSet(StringComparer.OrdinalIgnoreCase);
				for (var materialIndex = 0; materialIndex < sourceMaterialNames.Count; materialIndex++)
				{
					if (noDrawStems.Contains(StemOf(sourceMaterialNames[materialIndex])))
						noDrawMaterialIndices.Add(materialIndex);
				}
			}

			// ⑤ 对照表。**每一条都要有行**——包括"算过但没写进本 patch"和
			// "本 VPK 自己带、模型没用到"。没有这张表，"少了一个材质"只能靠人肉比对。
			var reportedStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (sourceMaterialNames is not null)
			{
				var firstSourceIndexByMaterialId = new Dictionary<ulong, int>();
				foreach (var materialIndex in UsedMaterialIndices(plans, geometry!))
				{
					if (materialIndex < 0 || materialIndex >= sourceMaterialNames.Count)
						continue;
					var name = sourceMaterialNames[materialIndex];
					var stem = StemOf(name);
					if (!idByStem.TryGetValue(stem, out var materialId))
						continue;
					var mergedInto = firstSourceIndexByMaterialId.TryGetValue(materialId, out var first) ? first : (int?)null;
					if (mergedInto is null)
						firstSourceIndexByMaterialId[materialId] = materialIndex;
					materialOutcomes.Add(Row(materialIndex, name, stem, materialId, mergedInto));
					reportedStems.Add(stem);
				}
			}

			foreach (var stem in stems)
			{
				if (reportedStems.Contains(stem) || !idByStem.TryGetValue(stem, out var materialId))
					continue;
				materialOutcomes.Add(Row(-1, stem, stem, materialId, null));
			}

			VpkMaterialOutcome Row(int sourceIndex, string name, string stem, ulong materialId, int? mergedInto)
			{
				productByStem.TryGetValue(stem, out var product);
				identityByStem.TryGetValue(stem, out var identity);
				return new VpkMaterialOutcome(
					sourceIndex, name, materialId,
					product?.Material?.TemplateName ?? identity?.TemplateName ?? string.Empty,
					product?.Material?.BaseTexture ?? identity?.BaseTexture ?? string.Empty,
					mergedInto)
				{ Emitted = addedMaterialIds.Contains(materialId), Placeholder = fallbackSet.Contains(stem) };
			}
		}

		/// <param name="into">
		/// 写进哪个 session。<c>null</c> = 合并材质包（<see cref="materialSession"/>）。
		/// 材质预设传各自那份 —— 同一张 id 可以出现在多个预设里（它们内容相同），所以去重也按 session 算。
		/// </param>
		/// <param name="intoIds">与 <paramref name="into"/> 配套的"已写过"集合。</param>
		void TryEmitTexture(
			SynthesizedTexture texture,
			CanonicalPatchSession? into = null,
			HashSet<ulong>? intoIds = null)
		{
			var target = into ?? materialSession;
			var addedIds = intoIds ?? addedTextureIds;
			var scope = materialScope;
			var providedByVpk = scope is not null && scope.ContainsVtf(texture.SourcePath);
			var ownedHere = scope is null || scope.OwnsVtf(texture.SourcePath);

			// 贴图归谁：由本 VPK 提供的才写；派生出来的（遮罩 / 金属度 / 共享平面法线）
			// 不属于任何 VPK，它们是这个材质的一部分——材质在，它们就得在。
			//
			// **只有"纯贴图包"才让渡。** 拥有这张贴图的 VPK 里若一个 VMT 都没有，它会把自带贴图
			// 全部写出来（见 ④），此时让给它是对的。否则那个包只按"本包材质引用到的"筛一遍，
			// 我们这张就两头落空——实测 `ramune恶堕人鱼bill` 的 `基础材质` 包里只有 2 个 VMT，
			// 于是 body / metal / clothes 这些 albedo 一张都没落地，游戏里是荧光黄绿 + 洋红。
			if (!ownedHere && providedByVpk)
			{
				var ownerIsPureTexturePack =
					!scope!.TryGetVtfSource(texture.SourcePath, out var ownerVpkPath, out _)
					|| !scope.VpkOwnsAnyVmt(ownerVpkPath);
				if (ownerIsPureTexturePack)
				{
					if (reportedForeignTextures.Add(texture.SourcePath))
					{
						textureOutcomes.Add(new VpkTextureOutcome(
							texture.SourcePath, texture.Id, DescribeOrigin(texture.SourcePath), false,
							"这张贴图由别的 VPK 提供，归那个 VPK 的 patch"));
					}

					return;
				}
			}

			// ⚠️ **贴图 id 只用 basename 派生**（Python 侧的现状，见 Hd2AssetId 的注释），
			// 所以不同目录下的同名贴图会撞同一个 id。
			//
			// **顺序很关键：先查冲突，再去重。**
			// 旧实现是 `if (!addedTextureIds.Add(id)) return;` 在前面、冲突检查在后面 ——
			// 于是同一个 id 第二次出现时**在到达冲突检查之前就返回了**，那一段检查成了死代码，
			// 撞名永远只表现为"静默合并成一张"，没有任何报告。
			//
			// 撞名按**警告**报，不按诊断报：诊断会让整个 patch 消失（见下面的 `diagnostics.Count != 0`
			// 提前返回），而"某张图撞了名"不该连带把整件护甲弄没。宁可出一份带着说明的产物。
			if (textureSourcesById.TryGetValue(texture.Id, out var existingSource))
			{
				if (!string.Equals(existingSource, texture.SourcePath, StringComparison.OrdinalIgnoreCase))
				{
					warnings.Add(
						$"贴图 id 冲突：0x{texture.Id:x16} 同时来自 '{existingSource}' 与 '{texture.SourcePath}'"
						+ "（贴图 id 只按 basename 派生，不同目录同名会撞）；已保留先出现的那张，"
						+ "引用后者的部件会显示成前者的图案");
				}

				return;
			}

			textureSourcesById[texture.Id] = texture.SourcePath;
			addedIds.Add(texture.Id);
			// **报告口径与"写进哪个 session"是两件事。** `addedTextureIds` 记的是"这次转换里写过它"，
			// 预设路径下每张图只进最早需要它的那个 patch（共享贴图不重复），
			// 但报告里绝不能说"没写" —— 那会让用户以为一整包贴图都丢了。
			addedTextureIds.Add(texture.Id);
			target.AddEntry(new CanonicalPatchSessionEntry(
				new AssetKey(MaterialDependencyResolver.TextureTypeId, texture.Id),
				CanonicalPatchEntryOwnership.TargetOutput,
				texture.TocData,
				texture.GpuData,
				[],
				0, 0, 0, 0));
			textureCount++;
			textureOutcomes.Add(new VpkTextureOutcome(
				texture.SourcePath, texture.Id,
				providedByVpk ? DescribeOrigin(texture.SourcePath) : "派生（随材质）",
				true, string.Empty));
		}

		// 本 VPK 自己带、但既不是任何材质的底色、也没被写进去的贴图。
		// **必须逐条报出来**，否则"少了一张"永远只能靠人肉比对。
		void ReportSkippedTextures()
		{
			foreach (var name in materialScope!.OwnedVtfNames.Order(StringComparer.OrdinalIgnoreCase))
			{
				var id = Hd2AssetId.Texture(name, idNamespace);
				if (addedTextureIds.Contains(id))
					continue;
				textureOutcomes.Add(new VpkTextureOutcome(
					name, id, DescribeOrigin(name), false,
					plans.Count != 0
						? "模型 patch 只出 unit，模型 VPK 里的贴图不进 patch"
						// 有材质预设时"没写"多了一种原因：这个贴图只被**模型没用到的槽位**引用。
						// 那种槽不进任何预设，所以它不是问题，也不该混进警告。
						: presetSessions.Count != 0
							? "几何用到的槽位里没有材质的 $basetexture 指向它（模型没用到的槽，或法线/光照映射这类 HD2 模板用不到）"
							: "没有任何材质的 $basetexture 指向它（法线图、光照映射这类 HD2 模板用不到）"));
			}
		}

		string DescribeOrigin(string textureName)
		{
			if (materialScope is null || string.IsNullOrWhiteSpace(textureName))
				return string.Empty;
			return materialScope.TryGetVtfSource(textureName, out var vpkPath, out _)
				? Path.GetFileName(vpkPath)
				: string.Empty;
		}
	}

	/// <summary>Unit 真正用到的源材质下标（按三角形取，去重后排序）。</summary>
	/// <summary>
	/// 逐 section 的源材质：名字取自模型的材质表，id 取自这次转换算出来的对照表。
	/// <para>
	/// 对齐方式是<b>下标</b>：<c>mesh.Sections</c> 的顺序就是写进 Unit 的材质绑定顺序，
	/// 也是 <c>sections.json</c> 里 section 的顺序。写入方（<see cref="WardrobeSectionMapFile"/>）
	/// 会再用材质 id 自校验一次，所以即使这里错位，也不会把开关接到别的部件上。
	/// </para>
	/// </summary>
	/// <summary>
	/// 裙摆离体清空的偏移量（米）。读环境变量 <c>HD2_SKIRT_CLEARANCE</c>，缺省/非法 = 关。
	/// </summary>
	private static double ResolveSkirtClearance()
	{
		var raw = Environment.GetEnvironmentVariable("HD2_SKIRT_CLEARANCE");
		if (string.IsNullOrWhiteSpace(raw)) return 0;
		return double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
			&& value > 0 && value < 0.2
			? value
			: 0;
	}

	/// <summary>
	/// <c>HD2_NO_UV_TILE=1</c>：整体跳过 UV 整格归位（A/B 与退路）。
	/// <para>
	/// 与 <c>HD2_NO_NORMAL_MAP</c> / <c>HD2_NO_MATCAP_LAYER</c> 同一族：只影响转换那一刻，
	/// 改一次重转一次，不需要进产品界面。存在的理由见 <see cref="UvTileNormalizer"/> 顶部：
	/// 这是默认生效、会改变全部输出顶点表的几何处理，而它要修的机制还没查证。
	/// </para>
	/// </summary>
	private static bool ResolveUvTileDisabled()
		=> Environment.GetEnvironmentVariable("HD2_NO_UV_TILE") == "1";

	/// <summary>
	/// 从 TransformInfo 里找出 <c>hips</c> 的绑定世界位置（行主序矩阵，平移在 12/13/14）。
	/// 找不到就返回 null——绝不拿别的骨凑数，径向圆心错了会把裙子整体推歪。
	/// </summary>
	private static Vec3? FindPelvis(HD2ModAdaptation.PatchReconstruction.UnitMesh.UnitTransformInfo? info)
	{
		if (info is null) return null;
		var target = Hd2NameHash.Of("hips");
		var count = Math.Min(info.NameHashes.Count, info.Matrices.Count);
		for (var index = 0; index < count; index++)
		{
			if (info.NameHashes[index] != target) continue;
			var values = info.Matrices[index].Values;
			if (values.Count < 15) return null;
			return new Vec3(values[12], values[13], values[14]);
		}
		return null;
	}

	private static IReadOnlyList<VpkSectionSource> BuildSectionSources(
		RetargetedMesh mesh,
		IReadOnlyList<string>? sourceMaterialNames,
		IReadOnlyDictionary<int, ulong> materialIdsBySourceMaterial)
	{
		if (sourceMaterialNames is null || sourceMaterialNames.Count == 0)
			return [];
		var sources = new List<VpkSectionSource>(mesh.Sections.Count);
		foreach (var section in mesh.Sections)
		{
			var index = section.SourceMaterialIndex;
			if (index < 0 || index >= sourceMaterialNames.Count)
			{
				sources.Add(new VpkSectionSource(string.Empty, 0));
				continue;
			}

			sources.Add(new VpkSectionSource(
				StemOf(sourceMaterialNames[index]),
				materialIdsBySourceMaterial.TryGetValue(index, out var id) ? id : 0UL)
			{
				DefaultDisabled = section.DefaultDisabled,
			});
		}

		return sources;
	}

	private static IEnumerable<int> UsedMaterialIndices(IReadOnlyList<VpkUnitPlan> plans, SourceGeometry geometry)
		=> plans
			.SelectMany(plan => plan.Group.TriangleIndices)
			.Select(triangle => geometry.Triangles[triangle].MaterialIndex)
			.Distinct()
			.Order();

	/// <summary>
	/// 把"整块都用 <c>$no_draw</c> 材质"的三角形从计划里剔掉。
	/// <para>
	/// 剔除的是<b>三角形</b>而不是整个 Unit：一个 Unit 里通常既有要画的部件、也有 `$no_draw` 的，
	/// 按材质逐段剔除才是源侧的意思。剔除之后 section 自然只剩要画的那些——
	/// 不会留下指向"不存在的材质"的 section（那正是紫块的来源）。
	/// </para>
	/// <para>
	/// 整条 Unit 的三角形全被剔掉时，这条 Unit 不产出（记录一条警告，别让"少了几个 Unit"无声无息）。
	/// </para>
	/// </summary>
	private static IReadOnlyList<VpkUnitPlan> FilterNoDrawPlans(
		IReadOnlyList<VpkUnitPlan> plans,
		SourceGeometry? geometry,
		IReadOnlySet<int> noDrawMaterialIndices,
		List<string> warnings)
	{
		if (plans.Count == 0 || geometry is null || noDrawMaterialIndices.Count == 0) return plans;

		var filtered = new List<VpkUnitPlan>(plans.Count);
		var dropped = new List<string>();
		foreach (var plan in plans)
		{
			var kept = plan.Group.TriangleIndices
				.Where(triangle => !noDrawMaterialIndices.Contains(geometry.Triangles[triangle].MaterialIndex))
				.ToArray();
			if (kept.Length == 0)
			{
				dropped.Add(plan.Group.Name);
				continue;
			}

			filtered.Add(kept.Length == plan.Group.TriangleIndices.Count
				? plan
				: plan with { Group = plan.Group with { TriangleIndices = kept } });
		}

		if (dropped.Count != 0)
		{
			warnings.Add($"{dropped.Count} 个部件整块都是源侧 $no_draw（不绘制），已按 `--no-draw drop` 不产出："
				+ $"{string.Join("、", dropped.Take(8))}"
				+ (dropped.Count > 8 ? $"…（共 {dropped.Count} 个）" : string.Empty));
		}

		return filtered;
	}

	private static string StemOf(string materialName)
		=> Path.GetFileNameWithoutExtension(VmtDocument.NormalizePath(materialName));

	/// <summary>
	/// 由 Unit patch 名推出材质包名：把结尾的 <c>_N</c> 加一
	/// （<c>9ba626afa44a3aa3.patch_0</c> → <c>…_1</c>）。同一个存档用不同 patch 序号是常规做法。
	/// </summary>
	internal static string NextPatchIndexName(string patchFileName)
	{
		var separator = patchFileName.LastIndexOf('_');
		if (separator < 0 || separator == patchFileName.Length - 1
			|| !int.TryParse(patchFileName[(separator + 1)..], out var index))
			return patchFileName + ".materials";
		return $"{patchFileName[..separator]}_{index + 1}";
	}

	/// <summary>
	/// 把 <c>&lt;hex&gt;.patch_&lt;N&gt;</c> 的序号加 <paramref name="offset"/>。
	/// <para>
	/// 材质预设要一组文件（一个预设一个 patch），它们的序号必须连续且**确定**：调用方给的是基底名，
	/// 其余按族顺序往后排。认不出命名时退回 <c>.pN</c> 后缀 —— 不可达（内部调用都传
	/// <c>*.patch_N</c>），但宁可产出一个显眼的怪名字，也不要静默覆盖基底那份。
	/// </para>
	/// </summary>
	internal static string ShiftPatchIndex(string patchFileName, int offset)
	{
		if (offset == 0)
			return patchFileName;

		var marker = patchFileName.LastIndexOf(".patch_", StringComparison.OrdinalIgnoreCase);
		if (marker > 0
			&& int.TryParse(patchFileName[(marker + ".patch_".Length)..], out var index))
			return $"{patchFileName[..marker]}.patch_{index + offset}";

		return $"{patchFileName}.p{offset}";
	}
}
