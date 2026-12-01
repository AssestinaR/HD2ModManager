using HD2SourceMigration.VpkConversion;
using HD2SourceModel;

namespace HD2SourceMigration.Tests;

/// <summary>
/// 材质预设规划：把 mdl 的 skin family 表翻译成"几套预设、每套哪个槽换哪份材质"。
/// <para>
/// 这里钉的是**判据**，不是产物：预设的单位是"一族"（<c>m_nSkin</c> 一次换全部槽位）、
/// 输出名永远是 Unit 引用的那个名字、只有几何用到的槽才参与、预设名从包内目录派生。
/// </para>
/// <para>
/// 样本形状照抄实测（三份 L4D2 包）：材质名表是"所有预设的并集"，槽位数与材质名数相等，
/// 默认族是恒等表，变体族只改前几个槽、其余保持不变。
/// </para>
/// </summary>
public sealed class MaterialPresetPlanTests
{
	private static SourceModelDocument Model(string[] materials, string[][] families)
		=> new(48, "model", 0, [], [], materials, [])
		{
			// 与真实文件一致：槽位数 = 材质名数（L4D2 语料 3301/3301 成立）。
			SkinRefCount = families.Length == 0 ? 0 : families[0].Length,
			SkinFamilies = [.. families.Select((row, index) => new SourceSkinFamily(index, row))],
		};

	/// <summary>
	/// 4 个材质名、4 个槽、2 族：默认族恒等，变体族把前两个槽换掉、后两个（填充位）不动。
	/// 这正是实测的形状（樱羽艾玛 40 槽里前 17 个是真的、后面是填充）。
	/// </summary>
	private static SourceModelDocument TwoFamilies() => Model(
		["face", "body", "facealt", "bodyalt"],
		[
			["face", "body", "facealt", "bodyalt"],
			["facealt", "bodyalt", "facealt", "bodyalt"],
		]);

	[Fact]
	public void Describe_ReturnsNothingWhenTheModelHasASingleFamily()
	{
		// 一族 = 没有材质预设。退回"一个 VPK 一个材质 patch"的旧行为，不拆。
		var model = Model(["face", "body"], [["face", "body"]]);

		Assert.Empty(MaterialPresetPlan.Describe(model));
	}

	[Fact]
	public void Describe_ReturnsNothingWhenTheTableDoesNotMatchTheMaterialNames()
	{
		// 槽数 3 与材质名 2 对不上：任何映射都是猜的。
		var model = Model(["face", "body"], [["face", "body", "x"], ["face", "body", "y"]]);

		Assert.Equal(3, model.SkinRefCount);
		Assert.False(model.HasMaterialPresets);
		Assert.Empty(MaterialPresetPlan.Describe(model));
	}

	[Fact]
	public void Describe_KeepsTheSlotMaterialNameAsTheOutputName()
	{
		// 这是"换 patch 就换外观、Unit 不用动"的前提：输出名恒为 Unit 引用的那个名字。
		var presets = MaterialPresetPlan.Describe(TwoFamilies(), usedSlots: [0, 1]);

		Assert.Equal(2, presets.Count);

		Assert.Equal(0, presets[0].Index);
		Assert.Equal(["face", "body"], presets[0].Slots.Select(slot => slot.SlotMaterial));
		Assert.All(presets[0].Slots, slot => Assert.False(slot.IsChanged));

		Assert.Equal(1, presets[1].Index);
		Assert.Equal(["face", "body"], presets[1].Slots.Select(slot => slot.SlotMaterial));
		Assert.Equal(["facealt", "bodyalt"], presets[1].Slots.Select(slot => slot.SourceMaterial));
		Assert.All(presets[1].Slots, slot => Assert.True(slot.IsChanged));
	}

	[Fact]
	public void Describe_OnlyCoversTheSlotsGeometryActuallyUses()
	{
		// 实测樱羽艾玛：40 个槽里几何只用前 17 个，另外 23 个是作者列在表尾的变体材质。
		// 不筛掉的话每套预设都会白背 23 个材质。
		var presets = MaterialPresetPlan.Describe(TwoFamilies(), usedSlots: [1]);

		Assert.Single(presets[0].Slots);
		Assert.Equal(1, presets[0].Slots[0].Slot);
		Assert.Equal("body", presets[0].Slots[0].SlotMaterial);
		Assert.Equal("bodyalt", presets[1].Slots[0].SourceMaterial);
	}

	[Fact]
	public void Describe_CoversEverySlotTheAxisTouches_SoSiblingOptionsOverwriteCleanly()
	{
		// 不筛槽位时，覆盖范围是"这条轴换过的槽"，不是全部槽位、也不只是本族换的那几个。
		var presets = MaterialPresetPlan.Describe(TwoFamilies());

		Assert.Equal([0, 1], presets[1].Slots.Select(slot => slot.Slot));
		Assert.Equal([0, 1], presets[1].ChangedSlots.Select(slot => slot.Slot));
	}

	[Fact]
	public void Describe_IgnoresSlotIndicesOutsideTheTable()
	{
		var presets = MaterialPresetPlan.Describe(TwoFamilies(), usedSlots: [-1, 0, 7]);

		Assert.Single(presets[0].Slots);
		Assert.Equal(0, presets[0].Slots[0].Slot);
	}

	[Fact]
	public void Describe_WritesTheDefaultMaterialBackForSlotsTheAxisChangedButThisFamilyDidNot()
	{
		// **回写条目不是多余的**：同轴的兄弟选项换过这个槽，本族不写回就会留下别人的半套。
		// 实测樱羽艾玛：white 不换 `TAC 3`，但 blue 换过 —— 选 white 时那一格必须是 origin 的。
		var model = Model(
			["face", "body", "hair"],
			[
				["face", "body", "hair"],
				["faceBlue", "body", "hair"],
				["face", "body", "hairWhite"],
			]);

		var presets = MaterialPresetPlan.Describe(model);

		// 一条轴 ⇒ 两条变体都覆盖 {0, 2}。
		Assert.Equal([0, 2], presets[1].Slots.Select(slot => slot.Slot));
		Assert.Equal([0, 2], presets[2].Slots.Select(slot => slot.Slot));

		// family 1 只换槽 0，槽 2 写回默认；family 2 反之。
		Assert.Equal("hair", presets[1].Slots[1].SourceMaterial);
		Assert.False(presets[1].Slots[1].IsChanged);
		Assert.Equal("face", presets[2].Slots[0].SourceMaterial);
		Assert.False(presets[2].Slots[0].IsChanged);
	}

	[Fact]
	public void Describe_NormalisesMaterialNamesSoUnitAndMaterialAgreeOnIds()
	{
		// 实测 2026-12-01 的 二阶堂希罗：mdl 声明的是 `Body` / `SV3` / `TAC 3`（带大写），
		// 而 unit 那条链用 StemOf 算 id（小写）。预设这条链若直接用声明名，
		// 算出来的是 hash("Body") —— unit 引用的材质在包里根本不存在，整片洋红。
		var model = Model(
			["Body", "SV3", "Body2"],
			[
				["Body", "SV3", "Body2"],
				["BodySakura", "SV3Sakura", "Body2"],
			]);

		var presets = MaterialPresetPlan.Describe(model);

		Assert.Equal(["body", "sv3", "body2"], presets[0].Slots.Select(slot => slot.SlotMaterial));
		// 这条轴只换过槽 0、1，所以变体只覆盖这两格；名字一律小写。
		Assert.Equal(["bodysakura", "sv3sakura"], presets[1].Slots.Select(slot => slot.SourceMaterial));
		Assert.Equal([0, 1], presets[1].ChangedSlots.Select(slot => slot.Slot));
	}

	[Fact]
	public void Describe_AlwaysCoversEveryUsedSlotOnTheDefaultFamily()
	{
		// 默认族 = "所有东西的默认值"，也是别的选项不覆盖时唯一的兜底。
		// 它通常不属于任何轴（作者的轴从 1 族起）—— 若也按轴过滤，基底会变成 0 个材质。
		var model = Model(
			["face", "body", "hair"],
			[
				["face", "body", "hair"],
				["faceBlue", "body", "hair"],
			]) with
		{
			MaterialGroups = [new SourceMaterialGroup("衣服颜色", 1, 1)],
		};

		var presets = MaterialPresetPlan.Describe(model);

		Assert.Equal([0, 1, 2], presets[0].Slots.Select(slot => slot.Slot));
		Assert.Equal([0], presets[1].Slots.Select(slot => slot.Slot));
	}

	[Fact]
	public void Describe_KeepsDifferentAxesOnDisjointSlotsSoTheyCanBeCombined()
	{
		// 用户明确说过"不必做成互斥"：衣服与头发是两条轴，可以同时启用。
		// 前提是两条轴覆盖的槽位**不重叠**，否则后启用的那条会把另一条盖回默认。
		var model = Model(
			["face", "body", "hair"],
			[
				["face", "body", "hair"],
				["faceBlue", "body", "hair"],
				["face", "body", "hairWhite"],
			]) with
		{
			MaterialGroups = [new SourceMaterialGroup("衣服颜色", 1, 1), new SourceMaterialGroup("头发颜色", 2, 1)],
		};

		var presets = MaterialPresetPlan.Describe(model);

		Assert.Equal([0], presets[1].Slots.Select(slot => slot.Slot));
		Assert.Equal([2], presets[2].Slots.Select(slot => slot.Slot));
		Assert.Equal("衣服颜色", presets[1].Name);
		Assert.Equal("头发颜色", presets[2].Name);
	}

	[Fact]
	public void Describe_DerivesThePresetNameFromTheSharedFolderOfTheChangedMaterials()
	{
		// 实测作者的写法：按配色分目录，于是 blue / white 天生就是给人看的名字。
		static string? PathOf(string name) => name switch
		{
			"facealt" => "materials/emmalimbover/blue/ekufaceBlue",
			"bodyalt" => "materials\\emmalimbover\\blue\\tacblue",
			_ => null,
		};

		var presets = MaterialPresetPlan.Describe(TwoFamilies(), usedSlots: [0, 1], sourcePathOf: PathOf);

		Assert.Equal("blue", presets[1].Name);
		// 默认族没有换任何东西 ⇒ 派生不出目录 ⇒ 不猜。
		Assert.Null(presets[0].Name);
	}

	[Fact]
	public void Describe_ReturnsNoNameWhenTheChangedMaterialsLiveInDifferentFolders()
	{
		static string? PathOf(string name) => name switch
		{
			"facealt" => "materials/x/blue/facealt",
			"bodyalt" => "materials/x/white/bodyalt",
			_ => null,
		};

		var presets = MaterialPresetPlan.Describe(TwoFamilies(), usedSlots: [0, 1], sourcePathOf: PathOf);

		Assert.Null(presets[1].Name);
	}

	[Fact]
	public void Describe_ReturnsNoNameWhenAPathCannotBeResolved()
	{
		static string? PathOf(string name) => name == "facealt" ? "materials/x/blue/facealt" : null;

		var presets = MaterialPresetPlan.Describe(TwoFamilies(), usedSlots: [0, 1], sourcePathOf: PathOf);

		Assert.Null(presets[1].Name);
	}

	[Fact]
	public void Describe_ReportsASingleChangedSlotWithoutInventingOthers()
	{
		var model = Model(["a", "b", "a2"], [["a", "b", "a2"], ["a2", "b", "a2"]]);

		var preset = MaterialPresetPlan.Describe(model)[1];

		Assert.Single(preset.ChangedSlots);
		Assert.Equal(0, preset.ChangedSlots.Single().Slot);
	}

	[Fact]
	public void Describe_DropsNamesThatWouldLabelSeveralPresetsTheSame()
	{
		// 实测恋星milfy：9 个变体族的材质全在同一个目录下，派生出来全叫 koihoshi。
		// 界面上 10 行长得一模一样 ⇒ 名字等于没有 ⇒ 一律作废，改用"预设 N"。
		static string? PathOf(string name) => name.StartsWith("face", StringComparison.Ordinal)
			? "materials/koihoshi/x"
			: "materials/koihoshi/body";

		var model = Model(
			["face", "body", "face1", "face2"],
			[["face", "body", "face1", "face2"], ["face1", "body", "face1", "face2"], ["face2", "body", "face1", "face2"]]);

		var presets = MaterialPresetPlan.Describe(model, usedSlots: [0, 1], sourcePathOf: PathOf);

		Assert.Equal(3, presets.Count);
		Assert.All(presets, preset => Assert.Null(preset.Name));
	}

	[Fact]
	public void Describe_SkipsFamiliesThatChangeNothing()
	{
		// 实测恋星milfy 的第 9 族一个槽都没换：列出来只会让人以为选错了（点下去画面毫无变化）。
		var model = Model(
			["face", "body", "face1"],
			[["face", "body", "face1"], ["face1", "body", "face1"], ["face", "body", "face1"]]);

		var presets = MaterialPresetPlan.Describe(model, usedSlots: [0]);

		Assert.Equal(2, presets.Count);
		Assert.Equal(0, presets[0].Index);
		Assert.Equal(1, presets[1].Index);
	}

	[Fact]
	public void Describe_PrefersTheAuthorsGroupNameOverTheFolderName()
	{
		// mdl 里的 neko_material_group 是**作者自己写的**分组名，也正是 L4N 菜单显示的东西。
		// 组里有两族时补上序号（"衣服颜色 1/2"）；只有一族时就是组名本身。
		var model = Model(
			["face", "body", "face1", "hair1"],
			[
				["face", "body", "face1", "hair1"],
				["face1", "body", "face1", "hair1"],
				["face1", "body", "face1", "hair1"],
			]) with
		{
			MaterialGroups = [new SourceMaterialGroup("衣服颜色", 1, 2)],
		};

		var presets = MaterialPresetPlan.Describe(model, usedSlots: [0]);

		Assert.Equal(3, presets.Count);
		Assert.Null(presets[0].Name);
		Assert.Equal("衣服颜色 1", presets[1].Name);
		Assert.Equal("衣服颜色", presets[1].Group);
		Assert.Equal("衣服颜色 2", presets[2].Name);
	}
}
