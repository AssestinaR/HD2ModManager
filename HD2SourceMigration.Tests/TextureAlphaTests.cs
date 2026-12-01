using HD2SourceMigration.VpkConversion;

namespace HD2SourceMigration.Tests;

/// <summary>
/// alpha 判定的两条阈值。这是 alphaclip 切换的判据，判错的后果很具体：
/// <b>该镂空的地方成一片实心</b>，或者<b>不该镂空的地方被挖出洞</b>。
/// </summary>
public sealed class TextureAlphaTests
{
	/// <summary>造一片 RGBA：<paramref name="alphaOf"/> 决定每个像素的 alpha。</summary>
	private static byte[] BuildRgba(int pixels, Func<int, byte> alphaOf)
	{
		var rgba = new byte[pixels * 4];
		for (var i = 0; i < pixels; i++)
		{
			rgba[(i * 4) + 0] = 128;
			rgba[(i * 4) + 1] = 128;
			rgba[(i * 4) + 2] = 128;
			rgba[(i * 4) + 3] = alphaOf(i);
		}

		return rgba;
	}

	[Fact]
	public void FullyOpaqueAlphaIsNotMeaningful()
	{
		// DXT1 常量解出来就是恒 255。只看覆盖率会把它误判成"有 alpha"——所以必须有 spread 阈值。
		var stats = TextureAlpha.Measure(BuildRgba(1000, _ => 255));
		Assert.Equal(0, stats.Spread);
		Assert.Equal(0, stats.Coverage);
		Assert.False(stats.IsMeaningful);
	}

	[Fact]
	public void AWideAlphaRangeHidingOnlyAFewPixelsIsNotMeaningful()
	{
		// 有动态范围、但透明像素只有 0.1%（低于 0.5% 阈值）——那是噪声，不是镂空。
		var stats = TextureAlpha.Measure(BuildRgba(1000, i => i == 0 ? (byte)0 : (byte)255));
		Assert.Equal(255, stats.Spread);
		Assert.Equal(0, stats.Min);   // 第一个像素就是 0
		Assert.True(stats.Coverage < AlphaStats.CoverageThreshold);
		Assert.False(stats.IsMeaningful);
	}

	[Fact]
	public void ARealCutoutIsMeaningful()
	{
		// 一半透明、一半不透明——典型的蕾丝/镂空。
		var stats = TextureAlpha.Measure(BuildRgba(1000, i => i % 2 == 0 ? (byte)0 : (byte)255));
		Assert.Equal(255, stats.Spread);
		Assert.Equal(0, stats.Min);
		Assert.Equal(255, stats.Max);
		Assert.Equal(0.5, stats.Coverage, 3);
		Assert.True(stats.IsMeaningful);
	}

	// ------------------------------------------------------------------ 没有 alpha 数据
	//
	// 2026-12-01 实测（`二阶堂希罗`）：整包 37 个材质的底色 alpha 恒为 13（≈5%、零动态范围）。
	// 旧判据只排除 `Max ≤ 8`，13 漏了过去 → 被当成"≥95% 透明" → 裙子走 translucent 纯色模板
	// → 实机是一块平涂半透明的塑料布；而它在 L4D2 里是实心不透明的。

	[Fact]
	public void AConstantLowAlphaCarriesNoTransparencyInformation()
	{
		var stats = TextureAlpha.Measure(BuildRgba(1000, _ => 13));

		Assert.Equal(0, stats.Spread);
		Assert.False(stats.IsEmpty);                    // 13 > 8，旧的"空"判不出来
		Assert.False(stats.IsMeaningful);
		Assert.False(stats.IsUniformlyTranslucent);     // 13 < 26：不是"整体半透明"
		Assert.True(stats.IsTransparencyUnavailable);   // 新增：这一档算"没有数据"
		Assert.False(stats.IsEffectivelyTransparent);   // ⇒ 不再走纯色透明材质
	}

	[Fact]
	public void AConstantZeroAlphaIsUnavailableToo()
	{
		var stats = TextureAlpha.Measure(BuildRgba(1000, _ => 0));

		Assert.True(stats.IsEmpty);
		Assert.True(stats.IsTransparencyUnavailable);
		Assert.False(stats.IsEffectivelyTransparent);
	}

	[Fact]
	public void AConstantMidAlphaStaysUniformlyTranslucent()
	{
		// 玻璃鞋跟那一档（恒 102 = 40% 不透明）必须保住：动态范围 0 但值不低。
		var stats = TextureAlpha.Measure(BuildRgba(1000, _ => 102));

		Assert.Equal(0, stats.Spread);
		Assert.False(stats.IsTransparencyUnavailable);
		Assert.True(stats.IsUniformlyTranslucent);
		Assert.False(stats.IsEffectivelyTransparent);   // 它不是"几乎全透明"，走的是另一条路
	}

	[Fact]
	public void ARealMostlyTransparentMaskStillReachesTheTranslucentRoute()
	{
		// 有形状的"几乎全透明"（宝石/星芒那种）仍然该走纯色透明 —— 这条不能被上一条误伤。
		var stats = TextureAlpha.Measure(BuildRgba(1000, i => i % 50 == 0 ? (byte)255 : (byte)0));

		Assert.Equal(255, stats.Spread);
		Assert.False(stats.IsTransparencyUnavailable);
		Assert.True(stats.TransparentShare >= AlphaStats.EffectiveTransparentShareMin);
		Assert.True(stats.IsEffectivelyTransparent);
	}

	[Fact]
	public void ANarrowButWidespreadAlphaIsNotMeaningful()
	{
		// 整片都是同一个值 → spread = 0。
		var flat = TextureAlpha.Measure(BuildRgba(1000, _ => 254));
		Assert.Equal(0, flat.Spread);
		Assert.False(flat.IsMeaningful);

		// 边界：spread 恰好达到阈值，但**覆盖率是 0**——唯一的 252 不小于 250。
		// 这条钉的是"两个条件缺一不可"：只看 spread 就会把它判成镂空。
		// （注意均匀值永远 spread = 0，所以这个用例必须靠"一个值不齐"来构造。）
		var atSpreadThreshold = TextureAlpha.Measure(BuildRgba(1000, i => i == 0 ? (byte)252 : (byte)255));
		Assert.Equal(AlphaStats.SpreadThreshold, atSpreadThreshold.Spread);
		Assert.Equal(0, atSpreadThreshold.Coverage);
		Assert.False(atSpreadThreshold.IsMeaningful);

		// 两个条件都满足才算：spread = 255、覆盖率 1%。
		var both = TextureAlpha.Measure(BuildRgba(1000, i => i < 10 ? (byte)0 : (byte)255));
		Assert.Equal(255, both.Spread);
		Assert.True(both.Coverage >= AlphaStats.CoverageThreshold);
		Assert.True(both.IsMeaningful);
	}

	[Fact]
	public void MeasureRejectsMisalignedBuffers()
	{
		Assert.Throws<InvalidDataException>(() => TextureAlpha.Measure([]));
		Assert.Throws<InvalidDataException>(() => TextureAlpha.Measure(new byte[7]));
	}
}
