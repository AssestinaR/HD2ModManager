using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;

namespace HD2ModCore.Tests;

/// <summary>
/// 材质预设（mdl skin family）拆出来的多个材质 patch 在**存储/部署**这一侧的契约。
/// <para>
/// 转换器出的是"一个预设一个 patch"：第 0 个（编号最小的那份）装全部槽位材质，其余只装本族
/// 换掉的槽 —— 因为源侧的 <c>m_nSkin</c> 也是这个语义（本族没动的槽仍然用第 0 族那份）。
/// 于是有三条硬约束：
/// </para>
/// <list type="number">
/// <item>清单要把"编号最小那份"标成 <c>Required</c>；</item>
/// <item>部署时必须**总是**带上它 —— 用户取消勾选会让没被换到的部件缺材质（洋红）；</item>
/// <item>平铺编号要**按族顺序**，不能按文件名重排（顺序变了就等于换了语义）。</item>
/// </list>
/// <para>单族模型（绝大多数包）三条都不生效，行为与以前逐字节一致。</para>
/// </summary>
public sealed class MaterialPresetPatchesTests : IDisposable
{
	private const string Archive = "9ba626afa44a3aa3";
	private readonly string _root = Path.Combine(
		Path.GetTempPath(), "hd2-material-preset-tests", Guid.NewGuid().ToString("N"));

	public MaterialPresetPatchesTests() => Directory.CreateDirectory(_root);

	public void Dispose()
	{
		try
		{
			foreach (var path in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
				File.SetAttributes(path, System.IO.FileAttributes.Normal);
			Directory.Delete(_root, recursive: true);
		}
		catch { }
	}

	private string NewMod(string name = "host")
	{
		var root = Path.Combine(_root, name);
		Directory.CreateDirectory(Path.Combine(root, ModNodePayloadLayout.VpkPatchDirectoryName));
		return root;
	}

	private static string Payload(string modRoot) =>
		Path.Combine(modRoot, ModNodePayloadLayout.VpkPatchDirectoryName);

	private static void AddPatch(string modRoot, int index)
	{
		var path = Path.Combine(Payload(modRoot), $"{Archive}.patch_{index}");
		File.WriteAllText(path, "toc-" + index);
	}

	/// <summary>一个材质 VPK 出了 4 个材质 patch（4 套预设）的转换报告。</summary>
	private static VpkConversionReport PresetReport() => VpkConversionReport.TryParse($$"""
		{
		  "ok": true,
		  "patches": [
		    { "name": "host.vpk", "kind": "model", "unitPatch": "{{Archive}}.patch_0" },
		    {
		      "name": "materials.vpk",
		      "kind": "material",
		      "materialPatch": "{{Archive}}.patch_1",
		      "materialPatches": [
		        "{{Archive}}.patch_1",
		        "{{Archive}}.patch_2",
		        "{{Archive}}.patch_3",
		        "{{Archive}}.patch_4"
		      ]
		    }
		  ]
		}
		""")!;

	[Fact]
	public void TheLowestMaterialPatchOfASourceIsMarkedRequired()
	{
		var mod = NewMod();
		for (var index = 0; index <= 4; index++) AddPatch(mod, index);

		var document = SectionalPatchManifestFile.Build(Payload(mod), Archive, PresetReport(), DateTimeOffset.UtcNow);

		var materials = document.Patches.Where(entry => entry.Role == SectionalPatchRole.Material)
			.OrderBy(entry => entry.PatchIndex).ToArray();
		Assert.Equal([1, 2, 3, 4], materials.Select(entry => entry.PatchIndex));
		// 基底 = 编号最小那份（装全部槽位）。
		Assert.True(materials[0].Required);
		Assert.All(materials.Skip(1), entry => Assert.False(entry.Required));
	}

	[Fact]
	public void ASingleMaterialPatchIsNeverRequired()
	{
		// 单族模型：一个来源一个材质 patch，没有"基底/变体"之分，行为必须与以前一致。
		var mod = NewMod();
		AddPatch(mod, 0);
		AddPatch(mod, 1);

		var report = VpkConversionReport.TryParse($$"""
			{
			  "patches": [
			    { "name": "host.vpk", "kind": "model", "unitPatch": "{{Archive}}.patch_0",
			      "materialPatch": "{{Archive}}.patch_1" }
			  ]
			}
			""")!;

		var document = SectionalPatchManifestFile.Build(Payload(mod), Archive, report, DateTimeOffset.UtcNow);

		Assert.All(document.Patches, entry => Assert.False(entry.Required));
	}

	[Fact]
	public void TheRequiredBaseIsDeployedEvenWhenTheUserDisabledEveryMaterial()
	{
		var mod = NewMod();
		for (var index = 0; index <= 4; index++) AddPatch(mod, index);

		var document = SectionalPatchManifestFile.Build(Payload(mod), Archive, PresetReport(), DateTimeOffset.UtcNow);
		Assert.Null(SectionalPatchManifestFile.TryWrite(Payload(mod), document));

		// 用户明确关掉了全部材质（空集合 = 不是"没选"）。
		var (paths, _) = OverwriteMaterializer.ResolveMaterialLayers(mod, Array.Empty<string>());

		Assert.Equal([$"{Archive}.patch_1"], paths.Select(Path.GetFileName));
	}

	[Fact]
	public void TheBaseOfAPresetChainIsNamedDefaultColoursInsteadOfTheVpkName()
	{
		// 一串配色里，"第 0 族"就是默认那一套。用 VPK 名当选项名（实测长这样：
		// "樱羽艾玛—魔法少女的魔女裁判战术 for 材质"）玩家看不出这条是原始配色。
		var mod = NewMod();
		for (var index = 0; index <= 4; index++) AddPatch(mod, index);

		var document = SectionalPatchManifestFile.Build(Payload(mod), Archive, PresetReport(), DateTimeOffset.UtcNow);

		Assert.Equal("默认配色", document.Patches.Single(entry => entry.PatchIndex == 1).OptionName);
		// 变体没有预设名时退回"预设 N"，绝不会跟着基底一起叫默认配色。
		Assert.Equal("预设 1", document.Patches.Single(entry => entry.PatchIndex == 2).OptionName);
	}

	[Fact]
	public void DisabledVariantsAreNotDeployedButTheBaseIs()
	{
		var mod = NewMod();
		for (var index = 0; index <= 4; index++) AddPatch(mod, index);

		var document = SectionalPatchManifestFile.Build(Payload(mod), Archive, PresetReport(), DateTimeOffset.UtcNow);
		Assert.Null(SectionalPatchManifestFile.TryWrite(Payload(mod), document));

		// 用户只留了预设 3（white）。
		var (paths, _) = OverwriteMaterializer.ResolveMaterialLayers(mod, [$"{Archive}.patch_4"]);

		Assert.Equal(
			new[] { $"{Archive}.patch_1", $"{Archive}.patch_4" },
			paths.Select(Path.GetFileName).OrderBy(name => name, StringComparer.Ordinal));
	}

	[Fact]
	public void OldManifestsWithoutRequiredDeployExactlyWhatTheUserChose()
	{
		// 旧清单（没有 required 字段）：关掉全部材质就该一个都不装 —— 这条不能被新逻辑改掉。
		var mod = NewMod();
		AddPatch(mod, 0);
		AddPatch(mod, 1);
		File.WriteAllText(Path.Combine(Payload(mod), SectionalPatchManifest.FileName), $$"""
			{
			  "schema": "hd2mod.patch-groups/1",
			  "generatedUtc": "2026-11-01T00:00:00+00:00",
			  "patches": [
			    { "patchIndex": 0, "archiveHex16": "{{Archive}}", "role": "unit" },
			    { "patchIndex": 1, "archiveHex16": "{{Archive}}", "role": "material", "optionName": "我的材质" }
			  ]
			}
			""");

		var (paths, _) = OverwriteMaterializer.ResolveMaterialLayers(mod, Array.Empty<string>());

		Assert.Empty(paths);
	}

	[Fact]
	public void TheOptionListSurfacesWhichRowIsRequired()
	{
		var mod = NewMod();
		for (var index = 0; index <= 4; index++) AddPatch(mod, index);
		var document = SectionalPatchManifestFile.Build(Payload(mod), Archive, PresetReport(), DateTimeOffset.UtcNow);
		Assert.Null(SectionalPatchManifestFile.TryWrite(Payload(mod), document));

		var options = MaterialOptionSettings.Read(mod);

		var required = options.Where(option => option.Required).ToArray();
		Assert.Single(required);
		Assert.Equal($"{Archive}.patch_1", required[0].PatchFileName);
	}

	[Fact]
	public void CollectFlattensEveryMaterialPatchOfASourceInItsDeclaredOrder()
	{
		// 平铺编号必须按报告里的顺序（族顺序）。按文件名重排会让"后部署覆盖同 id"换语义。
		var convert = Path.Combine(_root, "convert");
		foreach (var (directory, files) in new[]
		{
			("host", new[] { Archive + ".patch_0" }),
			("materials", new[] { Archive + ".patch_0", Archive + ".patch_1", Archive + ".patch_2", Archive + ".patch_3" }),
		})
		{
			var dir = Path.Combine(convert, directory);
			Directory.CreateDirectory(dir);
			foreach (var file in files)
				File.WriteAllText(Path.Combine(dir, file), directory + "|" + file);
		}

		File.WriteAllText(Path.Combine(convert, "host", "sections.json"), "{}");

		var raw = $$"""
			{
			  "patches": [
			    { "name": "host.vpk", "kind": "model", "unitPatch": "{{Archive}}.patch_0" },
			    {
			      "name": "materials.vpk", "kind": "material",
			      "materialPatch": "{{Archive}}.patch_0",
			      "materialPatches": [
			        "{{Archive}}.patch_0",
			        "{{Archive}}.patch_1",
			        "{{Archive}}.patch_2",
			        "{{Archive}}.patch_3"
			      ]
			    }
			  ]
			}
			""";
		var report = VpkConversionReport.TryParse(raw)!;

		var target = Path.Combine(_root, "mod", "sectional");
		var result = VpkPayloadCollector.Collect(convert, target, report, "host", raw);

		Assert.True(result.Succeeded, result.Error);
		Assert.Equal(1, result.UnitPatches);
		Assert.Equal(4, result.MaterialPatches);

		string Content(int index) =>
			File.ReadAllText(Path.Combine(target, $"{Archive}.patch_{index}"));

		Assert.Equal("host|" + Archive + ".patch_0", Content(0));
		Assert.Equal("materials|" + Archive + ".patch_0", Content(1));
		Assert.Equal("materials|" + Archive + ".patch_3", Content(4));

		// **报告必须跟着改成平铺后的名字**，`materialPatches` 数组也要改。
		// 只改单值的 `materialPatch` 会造成报告自相矛盾（实测 2026-11-28：materialPatch=patch_11
		// 而 materialPatches 还是 patch_0..patch_9），于是 patches.json 按文件名匹配全部错位，
		// 材质选项名塌成「模型内置材质」。
		Assert.NotNull(result.ReportJson);
		var rewritten = VpkConversionReport.TryParse(result.ReportJson!);
		Assert.NotNull(rewritten);
		var materialSource = rewritten!.Patches.Single(patch => patch.Name == "materials.vpk");
		Assert.Equal(
			new[] { $"{Archive}.patch_1", $"{Archive}.patch_2", $"{Archive}.patch_3", $"{Archive}.patch_4" },
			materialSource.AllMaterialPatches);
		Assert.Equal($"{Archive}.patch_1", materialSource.MaterialPatch);
	}

	[Fact]
	public void RebuildDoesNotCarryOldOptionNamesAcrossAPatchShapeChange()
	{
		// 实测 2026-11-28：材质包从"1 份材质 patch"变成"1 基底 + 9 预设"之后，按序号继承把旧那行的
		// 名字（模型内置材质）接到了新的第 1 份上，于是 10 行全叫模型内置材质。
		// 序号在两种形状之间没有对应关系 ⇒ 形状变了就一个字段都不继承。
		var mod = NewMod();
		for (var index = 0; index <= 4; index++) AddPatch(mod, index);

		var previous = new SectionalPatchManifestDocument(
			SectionalPatchManifest.CurrentSchema,
			DateTimeOffset.UtcNow.AddDays(-1),
			[
				new SectionalPatchGroupEntry(0, Archive, SectionalPatchRole.Unit, "host.vpk"),
				new SectionalPatchGroupEntry(1, Archive, SectionalPatchRole.Material, "materials.vpk", "模型内置材质"),
			]);

		var document = SectionalPatchManifestFile.Build(
			Payload(mod), Archive, PresetReport(), DateTimeOffset.UtcNow, null, previous);

		Assert.Equal("默认配色", document.Patches.Single(entry => entry.PatchIndex == 1).OptionName);
		Assert.Equal("预设 1", document.Patches.Single(entry => entry.PatchIndex == 2).OptionName);
		Assert.DoesNotContain(document.Patches, entry => entry.OptionName == "模型内置材质");
	}

	[Fact]
	public void RebuildKeepsUserNamesWhenThePatchShapeIsUnchanged()
	{
		// 形状没变时必须继续继承用户改的名字 —— 否则每次重转都会把用户起的名抹掉。
		var mod = NewMod();
		AddPatch(mod, 0);
		AddPatch(mod, 1);

		var report = VpkConversionReport.TryParse($$"""
			{
			  "patches": [
			    { "name": "host.vpk", "kind": "model", "unitPatch": "{{Archive}}.patch_0" },
			    { "name": "materials.vpk", "kind": "material", "materialPatch": "{{Archive}}.patch_1" }
			  ]
			}
			""")!;

		var previous = new SectionalPatchManifestDocument(
			SectionalPatchManifest.CurrentSchema,
			DateTimeOffset.UtcNow.AddDays(-1),
			[
				new SectionalPatchGroupEntry(0, Archive, SectionalPatchRole.Unit, "host.vpk"),
				new SectionalPatchGroupEntry(1, Archive, SectionalPatchRole.Material, "materials.vpk", "我起的名字"),
			]);

		var document = SectionalPatchManifestFile.Build(
			Payload(mod), Archive, report, DateTimeOffset.UtcNow, null, previous);

		Assert.Equal("我起的名字", document.Patches.Single(entry => entry.PatchIndex == 1).OptionName);
	}
}
