using static HD2SourceModel.Tests.SourceFormatFixtures;

namespace HD2SourceModel.Tests;

/// <summary>
/// skin family（材质预设）表：<c>numskinref</c> / <c>numskinfamilies</c> / <c>skinindex</c>。
/// <para>
/// <b>这张表是"一个材质 VPK 里装着几套互斥材质"的唯一权威答案。</b>实测三份 L4D2 包
/// （樱羽艾玛 / 橘雪莉 / 二阶堂希罗）都是 4 族：模型只引用默认族，另外三套同在材质包里、
/// 靠 <c>m_nSkin</c> 切换。不读它，那三套就永远是"带了但选不到"的死重量。
/// </para>
/// <para>
/// 这里只钉"解析逻辑对不对"；"对格式的理解对不对"由实物样本上的
/// <c>hd2mod vpk presets</c> 复核（样本不在仓库里，见 <see cref="RealSourceModelTests"/> 的取舍）。
/// </para>
/// </summary>
public sealed class SourceSkinFamilyTests
{
	private static BodyPartSpec[] OneBodyPart() =>
		[new("head", [new ModelSpec("m0", 6, 0, [new MeshSpec(0, 6, 0)])])];

	/// <summary>
	/// 4 个材质名、4 个槽、2 族 —— 实测形状的最小化版本：材质名表是所有族的**并集**，
	/// 槽位数 = 材质名数，默认族恒等，变体族只改前两个槽（后两个是填充位）。
	/// </summary>
	private static byte[] TwoFamilyMdl(int[][]? families = null) => BuildMdl(
		"survivor_namvet",
		48,
		[new BoneSpec("root", -1)],
		OneBodyPart(),
		["face", "body", "faceAlt", "bodyAlt"],
		families ?? [[0, 1, 2, 3], [2, 3, 2, 3]]);

	private static int IntAt(byte[] mdl, int offset) =>
		System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(offset));

	private static void WriteInt(byte[] mdl, int offset, int value) =>
		System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(mdl.AsSpan(offset), value);

	[Fact]
	public void Read_ExposesEverySkinFamilyWithItsPerSlotMaterialNames()
	{
		var model = SourceModelReader.Read(TwoFamilyMdl());

		Assert.Equal(4, model.SkinRefCount);
		Assert.Equal(2, model.SkinFamilies.Count);
		Assert.Equal(["face", "body", "faceAlt", "bodyAlt"], model.SkinFamilies[0].Materials);
		Assert.Equal(["faceAlt", "bodyAlt", "faceAlt", "bodyAlt"], model.SkinFamilies[1].Materials);
		Assert.Equal(0, model.SkinFamilies[0].Index);
		Assert.Equal(1, model.SkinFamilies[1].Index);
		Assert.True(model.HasMaterialPresets);
	}

	[Fact]
	public void Read_TreatsASingleFamilyAsNoPresets()
	{
		// 绝大多数模型就是这个形状：有这张表，但只有默认族 ⇒ 没有"多套材质"可言。
		var model = SourceModelReader.Read(TwoFamilyMdl([[0, 1, 2, 3]]));

		Assert.Equal(4, model.SkinRefCount);
		Assert.Single(model.SkinFamilies);
		Assert.False(model.HasMaterialPresets);
		Assert.DoesNotContain(model.Diagnostics, item => item.Code.StartsWith("Skin", StringComparison.Ordinal));
	}

	[Fact]
	public void Read_LeavesTheTableEmptyWhenTheModelDoesNotDeclareIt()
	{
		var model = SourceModelReader.Read(TwoFamilyMdl([]));

		Assert.Equal(0, model.SkinRefCount);
		Assert.Empty(model.SkinFamilies);
		Assert.False(model.HasMaterialPresets);
		Assert.DoesNotContain(model.Diagnostics, item => item.Code.StartsWith("Skin", StringComparison.Ordinal));
	}

	[Fact]
	public void Read_RefusesToCallItPresetsWhenSlotCountDisagreesWithMaterialCount()
	{
		// 第 0 族 3 个槽、而材质名只有 4 个 —— 下标映射随时会错位。
		// 表照样交出去（它确实是文件里的数据），但不得被当成"可拆分的预设"。
		var model = SourceModelReader.Read(TwoFamilyMdl([[0, 1, 2], [3, 0, 1]]));

		Assert.Equal(3, model.SkinRefCount);
		Assert.Equal(2, model.SkinFamilies.Count);
		Assert.False(model.HasMaterialPresets);
		Assert.Contains(model.Diagnostics, item => item.Code == "SkinRefCountMismatch");
	}

	[Fact]
	public void Read_RejectsAnOutOfBoundsSkinTable()
	{
		var mdl = TwoFamilyMdl();
		WriteInt(mdl, 228, mdl.Length + 4096);

		var model = SourceModelReader.Read(mdl);

		Assert.Empty(model.SkinFamilies);
		Assert.Equal(0, model.SkinRefCount);
		Assert.Contains(model.Diagnostics, item => item.Code == "SkinTableUnreadable");
	}

	[Fact]
	public void Read_RejectsAnAbsurdFamilyCount()
	{
		var mdl = TwoFamilyMdl();
		WriteInt(mdl, 224, 100_000);

		var model = SourceModelReader.Read(mdl);

		Assert.Empty(model.SkinFamilies);
		Assert.Contains(model.Diagnostics, item => item.Code == "SkinFamilyCountInvalid");
	}

	[Fact]
	public void Read_MarksSlotsThatPointAtNonexistentMaterials()
	{
		// 第 1 族的第 1 个槽指向 99，而材质名只有 4 个。
		// 表是「族 × 槽」的 u16 平铺：偏移 = (族 * 槽数 + 槽) * 2。
		var mdl = TwoFamilyMdl();
		var skinIndexStart = IntAt(mdl, 228);
		System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(
			mdl.AsSpan(skinIndexStart + (((1 * 4) + 1) * 2)), 99);

		var model = SourceModelReader.Read(mdl);

		Assert.Equal("faceAlt", model.SkinFamilies[1].Materials[0]);
		// 空串 = "这族的这个槽没有材质"，与"和默认族一样"是两件事。
		Assert.Equal(string.Empty, model.SkinFamilies[1].Materials[1]);
		Assert.Contains(model.Diagnostics, item => item.Code == "SkinRefIndexOutOfRange");
	}

	[Fact]
	public void Read_KeepsTheAliasingShapeWhereFamiliesShareMaterials()
	{
		// 实测 juxue 的 family 1 有槽位保持默认族不变（不是每一槽都换）。
		var model = SourceModelReader.Read(TwoFamilyMdl([[0, 1, 2, 3], [2, 1, 2, 3]]));

		Assert.Equal("faceAlt", model.SkinFamilies[1].Materials[0]);
		Assert.Equal("body", model.SkinFamilies[1].Materials[1]);
		Assert.True(model.HasMaterialPresets);
	}

	// ---------------------------------------------------------------- neko_material_group
	//
	// L4N 的材质选项**名字**在 mdl 的 KeyValues 块里（实测恋星milfy）：
	//
	//   mdlkeyvalue
	//   {
	//      left4neko { "name" "恋星milfy" }
	//      neko_material_group { "衣服颜色" { i 1 c 2 } "头发颜色" { i 3 c 2 } }
	//   }
	//
	// 族表（skinindex）本身没有任何名字，所以这是唯一的权威来源。

	private static byte[] GroupedMdl(string? keyValues) => BuildMdl(
		"survivor_namvet",
		48,
		[new BoneSpec("root", -1)],
		OneBodyPart(),
		["face", "body", "faceAlt", "bodyAlt"],
		[[0, 1, 2, 3], [2, 3, 2, 3], [0, 1, 2, 3], [0, 1, 2, 3]],
		keyValues);

	[Fact]
	public void Read_ReadsNekoMaterialGroupsFromTheKeyValueBlock()
	{
		var model = SourceModelReader.Read(GroupedMdl("""
			mdlkeyvalue
			{
			left4neko { "name" "恋星milfy" "scale" "1"  }

			neko_material_group { "衣服颜色" { i 1 c 2 } "头发颜色" { i 3 c 1 }}
			}
			"""));

		Assert.Equal(2, model.MaterialGroups.Count);
		Assert.Equal("衣服颜色", model.MaterialGroups[0].Name);
		Assert.Equal(1, model.MaterialGroups[0].FirstFamily);
		Assert.Equal(2, model.MaterialGroups[0].Count);
		Assert.Equal("头发颜色", model.MaterialGroups[1].Name);
		// 族 0 不属于任何分组（它是默认族）。
		Assert.Null(model.MaterialGroupOf(0));
		Assert.Equal("衣服颜色", model.MaterialGroupOf(1)?.Name);
		Assert.Equal("衣服颜色", model.MaterialGroupOf(2)?.Name);
		Assert.Equal("头发颜色", model.MaterialGroupOf(3)?.Name);
	}

	[Fact]
	public void Read_LeavesGroupsEmptyWhenTheModelOnlyNamesItself()
	{
		// 实测三份 L4N 包都只有 left4neko { name } —— 它们的族是匿名的，调用方据此退回目录名。
		var model = SourceModelReader.Read(GroupedMdl("""
			mdlkeyvalue
			{
			left4neko { "name" "namvet"  }
			}
			"""));

		Assert.Empty(model.MaterialGroups);
		Assert.Null(model.MaterialGroupOf(1));
		Assert.True(model.HasMaterialPresets);
	}

	[Fact]
	public void Read_DropsMaterialGroupsWithoutAUsableRange()
	{
		var model = SourceModelReader.Read(GroupedMdl("""
			mdlkeyvalue
			{
			neko_material_group { "坏的" { c 2 } "好的" { i 0 c 1 } }
			}
			"""));

		Assert.Single(model.MaterialGroups);
		Assert.Equal("好的", model.MaterialGroups[0].Name);
		Assert.Contains(model.Diagnostics, item => item.Code == "MaterialGroupInvalid");
	}

	[Fact]
	public void Read_IgnoresAKeyValueBlockThatPointsOutsideTheFile()
	{
		var mdl = GroupedMdl("""
			mdlkeyvalue
			{
			neko_material_group { "衣服颜色" { i 1 c 2 } }
			}
			""");
		WriteInt(mdl, 312, mdl.Length + 4096);

		var model = SourceModelReader.Read(mdl);

		Assert.Empty(model.MaterialGroups);
		Assert.Contains(model.Diagnostics, item => item.Code == "KeyValueBlockUnreadable");
	}
}
