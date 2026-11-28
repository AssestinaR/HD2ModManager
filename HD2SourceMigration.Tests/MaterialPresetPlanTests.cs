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
		["face", "body", "faceAlt", "bodyAlt"],
		[
			["face", "body", "faceAlt", "bodyAlt"],
			["faceAlt", "bodyAlt", "faceAlt", "bodyAlt"],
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
		Assert.Equal(["faceAlt", "bodyAlt"], presets[1].Slots.Select(slot => slot.SourceMaterial));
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
		Assert.Equal("bodyAlt", presets[1].Slots[0].SourceMaterial);
	}

	[Fact]
	public void Describe_KeepsTheFillerSlotsUnchangedWhenNoGeometryIsGiven()
	{
		// 不筛槽位时填充位也在表里；它们与默认族相同，所以"换内容"的个数只算真正换掉的。
		var presets = MaterialPresetPlan.Describe(TwoFamilies());

		Assert.Equal(4, presets[1].Slots.Count);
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
	public void Describe_FallsBackToTheSlotMaterialWhenAFamilyLeavesASlotAlone()
	{
		// 实测 juxue 的 family 1 有槽位保持默认族不变 —— 那不是"空材质"，是"这一族这块没换"。
		var model = Model(["face", "body", "faceAlt"], [["face", "body", "faceAlt"], ["faceAlt", string.Empty, "faceAlt"]]);

		var presets = MaterialPresetPlan.Describe(model, usedSlots: [0, 1]);

		Assert.Equal("faceAlt", presets[1].Slots[0].SourceMaterial);
		Assert.True(presets[1].Slots[0].IsChanged);
		Assert.Equal("body", presets[1].Slots[1].SourceMaterial);
		Assert.False(presets[1].Slots[1].IsChanged);
	}

	[Fact]
	public void Describe_DerivesThePresetNameFromTheSharedFolderOfTheChangedMaterials()
	{
		// 实测作者的写法：按配色分目录，于是 blue / white 天生就是给人看的名字。
		static string? PathOf(string name) => name switch
		{
			"faceAlt" => "materials/emmalimbover/blue/ekufaceBlue",
			"bodyAlt" => "materials\\emmalimbover\\blue\\tacblue",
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
			"faceAlt" => "materials/x/blue/faceAlt",
			"bodyAlt" => "materials/x/white/bodyAlt",
			_ => null,
		};

		var presets = MaterialPresetPlan.Describe(TwoFamilies(), usedSlots: [0, 1], sourcePathOf: PathOf);

		Assert.Null(presets[1].Name);
	}

	[Fact]
	public void Describe_ReturnsNoNameWhenAPathCannotBeResolved()
	{
		static string? PathOf(string name) => name == "faceAlt" ? "materials/x/blue/faceAlt" : null;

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
