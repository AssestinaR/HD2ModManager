using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace HD2SourceModel;

/// <summary>
/// 解析 Source 引擎的 <c>.mdl</c>：骨架（含 jigglebone 参数）、bodypart / model / mesh 结构、材质路径。
/// <para>
/// 本类只读文件、只产出记录，不抛异常处理"数据不对"——凡是可疑之处都记进
/// <see cref="SourceModelDocument.Diagnostics"/>，让 <c>legacy inspect</c> 能把问题报出来而不是崩掉。
/// </para>
/// <para>
/// Parses a Source <c>.mdl</c>: the skeleton (including jigglebone parameters), the
/// bodypart/model/mesh tree, and the material paths.  Questionable data becomes a diagnostic
/// rather than an exception, so an inspection command can report it instead of crashing.
/// </para>
/// </summary>
public static class SourceModelReader
{
	/// <summary>
	/// <c>mstudiobone_t</c> 在 v44..v53 都是 216 字节。这个范围是实测出来的，不是猜的：
	/// 本机 97 个求生之路 2 的 VPK 里主模型版本分别是 44 / 48 / 49 / 53，用 216 解析<b>全部</b>
	/// 通过自洽性检查（父级下标全部落在范围内、bind 矩阵全部可逆），用 184 则几乎全部失败。
	/// </summary>
	private const int MinimumBoneStrideVersion = 44;

	/// <summary>见 <see cref="MinimumBoneStrideVersion"/>；v53 是求生之路 2 实际使用的版本。</summary>
	private const int MaximumBoneStrideVersion = 53;

	private const int BoneStride = 216;
	private const int BonePoseToBoneOffset = 96;
	private const int BoneProcTypeOffset = 164;
	private const int BoneProcIndexOffset = 168;

	private const int TextureStride = 64;
	private const int BodyPartStride = 16;
	private const int ModelStride = 148;
	private const int MeshStride = 116;

	private const int VersionOffset = 4;
	private const int ChecksumOffset = 8;
	private const int NameOffset = 12;
	private const int NameLength = 64;
	private const int BoneCountOffset = 156;
	private const int BoneOffsetOffset = 160;
	private const int TextureCountOffset = 204;
	private const int TextureOffsetOffset = 208;
	// 材质**目录**表：引擎按这张表的顺序找 materials/<目录>/<名字>.vmt，第一个存在的胜出。
	private const int CdTextureCountOffset = 212;
	private const int CdTextureOffsetOffset = 216;
	// skin family（材质预设）表：numskinref / numskinfamilies / skinindex。
	//
	// ⚠️ 这三个 int 长期被跳过（216 → 232），于是"一个包里装多套材质"这件事在我们这边
	// 完全看不见：只按**槽位**取材质名，等于永远只认默认族（第 0 族）。
	// 实测三份 L4D2 包（樱羽艾玛 / 橘雪莉 / 二阶堂希罗）都是 numskinfamilies = 4，
	// 材质包里按 preset 分目录存着另外三套 —— 它们进得包、选不到，就是"缺材质"的真身。
	private const int SkinRefCountOffset = 220;
	private const int SkinFamilyCountOffset = 224;
	private const int SkinIndexOffset = 228;
	private const int BodyPartCountOffset = 232;
	private const int BodyPartOffsetOffset = 236;
	// mdl 的 KeyValues 块（`mdlkeyvalue { … }`）：+312 = 块在文件里的绝对偏移，+316 = 长度（含结尾 NUL）。
	//
	// L4N 用这个块补上"族表本身没有的东西"，其中 `neko_material_group` 就是游戏里那几行
	// 材质选项的**名字**。实测三个包/两个版本：+312/+316 都对得上，块是 UTF-8 文本。
	private const int KeyValueOffsetOffset = 312;
	private const int KeyValueLengthOffset = 316;
	private const int MaxKeyValueLength = 256 * 1024;

	/// <summary>KeyValues 块的兜底解码器（GBK 936）；拿不到时退回单字节直通，绝不把整块判死。</summary>
	private static readonly Encoding FallbackKeyValueEncoding = CreateFallbackKeyValueEncoding();

	private static Encoding CreateFallbackKeyValueEncoding()
	{
		try
		{
			Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
			return Encoding.GetEncoding(936);
		}
		catch (Exception)
		{
			return Encoding.Latin1;
		}
	}

	/// <summary><c>STUDIO_PROC_JIGGLE</c>：<c>proctype</c> 取这个值表示该骨挂了弹簧参数。</summary>
	private const int ProcedureTypeJiggle = 5;

	private const int JiggleParameterCount = 29;
	private const int JiggleBlockLength = 4 + (JiggleParameterCount * 4);

	private const int MaxBoneCount = 4096;
	private const int MaxBodyPartCount = 1024;
	private const int MaxModelCountPerBodyPart = 1024;
	private const int MaxMeshCountPerModel = 4096;
	private const int MaxTextureCount = 4096;
	private const int MaxCdTextureCount = 256;
	/// <summary>材质预设的族数上限。真实包是 1~4 族，64 已经宽得离谱，只用来挡坏文件。</summary>
	private const int MaxSkinFamilyCount = 64;
	private const int VertexStride = 48;

	public static SourceModelDocument Read(byte[] mdl)
	{
		ArgumentNullException.ThrowIfNull(mdl);
		var diagnostics = new List<SourceModelDiagnostic>();

		if (mdl.Length < 408)
			throw new InvalidDataException($"MDL 太小（{mdl.Length} 字节），不是有效的模型文件。");

		if (mdl[0] != (byte)'I' || mdl[1] != (byte)'D' || mdl[2] != (byte)'S' || mdl[3] != (byte)'T')
			throw new InvalidDataException("MDL magic 不是 IDST，不是 Source 模型文件。");

		var rawVersion = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(VersionOffset));
		var version = rawVersion;
		var maskedVersion = false;
		if (version is < MinimumBoneStrideVersion or > MaximumBoneStrideVersion)
		{
			// 版本字段的高字节可能是编译工具留下的标记（实测 0x1A000032 = v50 + 0x1A），取低 16 位再判一次。
			// 只有"本来就会被拒"的文件会走到这里，高字节为 0 的模型行为完全不变。
			version = rawVersion & 0xFFFF;
			if (version is < MinimumBoneStrideVersion or > MaximumBoneStrideVersion)
			{
				// 结构体步长按版本变化，本实现只覆盖 L4D2 所在的那一段；其余版本直接拒绝而不是猜。
				throw new NotSupportedException(
					$"MDL 版本 {rawVersion} 不在支持范围 v{MinimumBoneStrideVersion}..v{MaximumBoneStrideVersion}，" +
					"骨骼结构体步长可能与本实现不同。");
			}

			maskedVersion = true;
		}

		var checksum = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(ChecksumOffset));
		var name = ReadCString(mdl, NameOffset, NameLength) ?? string.Empty;

		var bones = ReadBones(mdl, diagnostics);
		// 放行低 16 位之前先确认解出来的是一具合理骨架；用错步长解出的父级下标几乎必然越界。
		if (maskedVersion && bones.Any(bone => bone.ParentIndex < -1 || bone.ParentIndex >= bones.Count))
			throw new NotSupportedException(
				$"MDL 版本 {rawVersion} 的高位不是 0，且按低 16 位 v{version} 解出的骨架不自洽，按不支持处理。");
		// 给占位骨名加**按来源模型派生**的命名空间（见 SourceBone.DisplayName 的 remarks）。
		// 在这里统一施加：读骨的时候还不知道模型身份，读完就能算了。
		bones = ApplyBoneNamespace(bones, name, checksum);
		var materials = ReadMaterialPaths(mdl, diagnostics);
		var materialRefs = ReadMaterialRefs(mdl, materials, diagnostics);
		var bodyParts = ReadBodyParts(mdl, diagnostics);
		var (skinRefCount, skinFamilies) = ReadSkinFamilies(mdl, materials, diagnostics);
		var materialGroups = ReadMaterialGroups(mdl, diagnostics);

		return new SourceModelDocument(version, name, checksum, bones, bodyParts, materials, diagnostics)
		{
			MaterialRefs = materialRefs,
			MaterialFolders = ReadCdTextures(mdl, diagnostics),
			SkinRefCount = skinRefCount,
			SkinFamilies = skinFamilies,
			MaterialGroups = materialGroups,
		};
	}

	/// <summary>
	/// 读 mdl 的 KeyValues 块，取出 L4N 的 <c>neko_material_group</c>（材质预设分组名）。
	/// <para>
	/// <b>为什么值得单独读。</b>族表（<c>skinindex</c>）只有下标，没有名字 —— 游戏里那几行选项叫
	/// "衣服颜色 1/2""头发颜色 1/2"，名字就在这个块里。实测恋星milfy 有四个组（各占两族）；
	/// 而三份 L4N 包只写了 <c>left4neko { name }</c>，没有分组 ⇒ 那边的族是匿名的（调用方据此退回目录名）。
	/// </para>
	/// <para>
	/// 整个块是纯文本，格式是 Valve KeyValues（裸值、引号串、花括号）。解析失败一律返回空表并记诊断，
	/// 绝不猜：名字错了只是难看，名字**接错行**会把 A 配色标成 B。
	/// </para>
	/// </summary>
	private static IReadOnlyList<SourceMaterialGroup> ReadMaterialGroups(
		byte[] mdl,
		List<SourceModelDiagnostic> diagnostics)
	{
		var offset = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(KeyValueOffsetOffset));
		var length = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(KeyValueLengthOffset));
		if (offset <= 0 || length <= 1)
			return [];
		if (offset + length > mdl.Length || length > MaxKeyValueLength)
		{
			diagnostics.Add(new SourceModelDiagnostic(
				"KeyValueBlockUnreadable",
				$"mdl 的 KeyValues 块越界（offset={offset} length={length}，文件 {mdl.Length} 字节），"
				+ "已忽略；材质预设这一侧不会有名字。"));
			return [];
		}

		var text = DecodeKeyValueText(mdl.AsSpan(offset, length - 1));
		// 省掉整套解析：绝大多数模组根本没有这个条目。
		if (text.IndexOf("neko_material_group", StringComparison.OrdinalIgnoreCase) < 0)
			return [];

		KeyValueBlock root;
		try
		{
			root = ParseKeyValueBlock(text);
		}
		catch (FormatException exception)
		{
			diagnostics.Add(new SourceModelDiagnostic(
				"KeyValueBlockUnreadable", $"mdl 的 KeyValues 块解析失败，材质预设名字取不到：{exception.Message}"));
			return [];
		}

		var groups = new List<SourceMaterialGroup>();
		foreach (var block in FindBlocks(root, "neko_material_group"))
		{
			foreach (var (name, entry) in block.Children)
			{
				var first = int.TryParse(entry.Values.GetValueOrDefault("i"), out var start) ? start : -1;
				var count = int.TryParse(entry.Values.GetValueOrDefault("c"), out var size) ? size : 0;
				if (first < 0 || count <= 0)
				{
					diagnostics.Add(new SourceModelDiagnostic(
						"MaterialGroupInvalid",
						$"neko_material_group 里的「{name}」缺少可用的 i/c（实测写法是 {{ i 1 c 2 }}），已忽略。"));
					continue;
				}

				groups.Add(new SourceMaterialGroup(name, first, count));
			}
		}

		return groups;
	}

	/// <summary>在整棵 KeyValues 树里找指定名字的块（名字不区分大小写，允许出现在任意层）。</summary>
	private static IEnumerable<KeyValueBlock> FindBlocks(KeyValueBlock root, string name)
	{
		foreach (var (childName, child) in root.Children)
		{
			if (string.Equals(childName, name, StringComparison.OrdinalIgnoreCase))
			{
				yield return child;
				continue;
			}

			foreach (var nested in FindBlocks(child, name))
				yield return nested;
		}
	}

	/// <summary>KeyValues 块里的一个 <c>{ … }</c>：裸值进 <see cref="Values"/>，子块进 <see cref="Children"/>。</summary>
	private sealed class KeyValueBlock
	{
		public Dictionary<string, string> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

		public Dictionary<string, KeyValueBlock> Children { get; } = new(StringComparer.OrdinalIgnoreCase);
	}

	/// <summary>
	/// 解析 mdl 的 KeyValues 文本。只认"键 值"与"键 { 块 }"两种形态 —— 这个块里就这两种。
	/// <para>第一个 token 是根键（<c>mdlkeyvalue</c>），返回它下面那个块。</para>
	/// </summary>
	private static KeyValueBlock ParseKeyValueBlock(string text)
	{
		var tokens = TokenizeKeyValues(text);
		var index = 0;
		if (tokens.Count < 2 || tokens[1] != "{")
			throw new FormatException("第一层不是「名字 + 块」。");

		index = 2;
		return ParseKeyValueBody(tokens, ref index);
	}

	private static KeyValueBlock ParseKeyValueBody(List<string> tokens, ref int index)
	{
		var block = new KeyValueBlock();
		while (index < tokens.Count)
		{
			var token = tokens[index];
			if (token == "}")
			{
				index++;
				return block;
			}

			index++;
			if (index >= tokens.Count)
				throw new FormatException($"键 {token} 后面没有值。");

			if (tokens[index] == "{")
			{
				index++;
				block.Children[token] = ParseKeyValueBody(tokens, ref index);
				continue;
			}

			block.Values[token] = tokens[index];
			index++;
		}

		// 提前结尾（缺右花括号）：能读多少算多少，别把整份丢掉。
		return block;
	}

	private static List<string> TokenizeKeyValues(string text)
	{
		var tokens = new List<string>();
		var index = 0;
		while (index < text.Length)
		{
			var current = text[index];
			if (char.IsWhiteSpace(current))
			{
				index++;
				continue;
			}

			if (current == '/' && index + 1 < text.Length && text[index + 1] == '/')
			{
				while (index < text.Length && text[index] != '\n')
					index++;
				continue;
			}

			if (current is '{' or '}')
			{
				tokens.Add(current.ToString());
				index++;
				continue;
			}

			if (current == '"')
			{
				index++;
				var builder = new StringBuilder();
				while (index < text.Length && text[index] != '"')
				{
					if (text[index] == '\\' && index + 1 < text.Length && text[index + 1] == '"')
					{
						builder.Append('"');
						index += 2;
						continue;
					}

					builder.Append(text[index]);
					index++;
				}

				index++;   // 收尾引号
				tokens.Add(builder.ToString());
				continue;
			}

			var bare = new StringBuilder();
			while (index < text.Length
				&& !char.IsWhiteSpace(text[index])
				&& text[index] is not ('{' or '}' or '"'))
			{
				bare.Append(text[index]);
				index++;
			}

			if (bare.Length != 0)
				tokens.Add(bare.ToString());
		}

		return tokens;
	}

	/// <summary>KeyValues 块是 UTF-8；个别老工具写 GBK。两种都试，都不行就按替换字符解（不抛）。</summary>
	private static string DecodeKeyValueText(ReadOnlySpan<byte> raw)
	{
		var bytes = raw.ToArray();
		try
		{
			return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes);
		}
		catch (DecoderFallbackException)
		{
			return FallbackKeyValueEncoding.GetString(bytes);
		}
	}

	/// <summary>
	/// 读 skin family（材质预设）表：<c>numskinref</c> / <c>numskinfamilies</c> / <c>skinindex</c>。
	/// <para>
	/// <b>为什么要读它。</b>这是"一个材质 VPK 里装着几套互斥材质"的唯一权威答案。作者把 4 套配色
	/// 打进同一个包，模型靠 <c>m_nSkin</c> 选其中一套；不读这张表，我们就只能看到默认族那一套，
	/// 另外三套变成"带了但没人引用"的死重量。
	/// </para>
	/// <para>
	/// <b>读不出来一律不猜。</b>表头自相矛盾（槽数与材质名数不一致）、越界、族数离谱时，
	/// 只记诊断并把族表交空 —— 调用方据此退回"一个包一个材质 patch"的旧行为，
	/// 而不是拿半张表去拆包（那种错的后果是材质互相串味，且查不出来）。
	/// </para>
	/// </summary>
	private static (int SkinRefCount, IReadOnlyList<SourceSkinFamily> Families) ReadSkinFamilies(
		byte[] mdl,
		IReadOnlyList<string> materials,
		List<SourceModelDiagnostic> diagnostics)
	{
		var skinRefCount = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(SkinRefCountOffset));
		var familyCount = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(SkinFamilyCountOffset));
		var indexOffset = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(SkinIndexOffset));

		// 没有这张表：绝大多数模型是这种（numskinfamilies 为 0 或 1）。不是问题，不记诊断。
		if (familyCount <= 0)
			return (0, []);

		if (familyCount > MaxSkinFamilyCount)
		{
			diagnostics.Add(new SourceModelDiagnostic(
				"SkinFamilyCountInvalid", $"材质预设族数异常：{familyCount}（上限 {MaxSkinFamilyCount}），已忽略这张表。"));
			return (0, []);
		}

		if (skinRefCount <= 0 || skinRefCount > MaxTextureCount)
		{
			diagnostics.Add(new SourceModelDiagnostic(
				"SkinTableUnreadable", $"材质预设的槽位数异常：{skinRefCount}，已忽略这张表。"));
			return (0, []);
		}

		var tableLength = (long)familyCount * skinRefCount * sizeof(ushort);
		if (indexOffset <= 0 || indexOffset + tableLength > mdl.Length)
		{
			diagnostics.Add(new SourceModelDiagnostic(
				"SkinTableUnreadable",
				$"材质预设表越界：offset={indexOffset} 长度={tableLength}（文件 {mdl.Length} 字节），已忽略这张表。"));
			return (0, []);
		}

		// 槽位数与材质名数不一致 ⇒ 下标映射随时会错位。仍然把表交出去（它确实是文件里的数据），
		// 但 HasMaterialPresets 会因此为 false，调用方不会拿它拆包。
		if (skinRefCount != materials.Count)
		{
			diagnostics.Add(new SourceModelDiagnostic(
				"SkinRefCountMismatch",
				$"材质预设槽位数（{skinRefCount}）与材质名数（{materials.Count}）不一致；"
				+ "这张表不能用来判定材质变体。"));
		}

		var families = new List<SourceSkinFamily>(familyCount);
		var outOfRange = 0;
		for (var family = 0; family < familyCount; family++)
		{
			var names = new string[skinRefCount];
			for (var slot = 0; slot < skinRefCount; slot++)
			{
				var at = indexOffset + (((family * skinRefCount) + slot) * sizeof(ushort));
				var materialIndex = BinaryPrimitives.ReadUInt16LittleEndian(mdl.AsSpan(at));
				if (materialIndex < materials.Count)
					names[slot] = materials[materialIndex];
				else
				{
					// 空字符串 = "这族的这个槽没有材质"，与"和默认族一样"是两件事。
					names[slot] = string.Empty;
					outOfRange++;
				}
			}

			families.Add(new SourceSkinFamily(family, names));
		}

		if (outOfRange != 0)
		{
			diagnostics.Add(new SourceModelDiagnostic(
				"SkinRefIndexOutOfRange",
				$"材质预设表里有 {outOfRange} 个槽指向不存在的材质名（共 {materials.Count} 个），这些槽按「无材质」处理。"));
		}

		return (skinRefCount, families);
	}

	/// <summary>
	/// 读 mdl 头部声明的**材质目录表**（<c>cdtextures</c>）。
	/// <para>
	/// <b>这张表是"模型需要哪些材质"的权威答案。</b>引擎解析材质名时按这张表的**顺序**找
	/// <c>materials/&lt;目录&gt;/&lt;名字&gt;.vmt</c>，第一个存在的胜出；一个都找不到就是紫块。
	/// 以前我们只读了材质**名**、丢掉了目录，于是"同名的两个材质分属不同目录"时必然串味，
	/// 也没法回答"这个模型到底缺哪个材质"。
	/// </para>
	/// <para>目录串以反斜杠结尾（如 <c>diyu2026\GF2Exilium\Cheyanne\MaidenDebut\P2\</c>），这里统一成正斜杠、去尾斜杠。</para>
	/// </summary>
	private static IReadOnlyList<string> ReadCdTextures(byte[] mdl, List<SourceModelDiagnostic> diagnostics)
	{
		var count = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(CdTextureCountOffset));
		var offset = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(CdTextureOffsetOffset));
		if (count <= 0)
			return [];
		if (count > MaxCdTextureCount || offset <= 0 || offset + (count * 4) > mdl.Length)
		{
			diagnostics.Add(new SourceModelDiagnostic(
				"CdTextureTableUnreadable", $"材质目录表读不出来：count={count} offset={offset}。"));
			return [];
		}

		var folders = new List<string>(count);
		for (var index = 0; index < count; index++)
		{
			var stringOffset = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(offset + (index * 4)));
			var raw = stringOffset > 0 ? ReadCString(mdl, stringOffset, 260) : null;
			var normalized = (raw ?? string.Empty).Replace('\\', '/').Trim('/');
			if (normalized.Length != 0) folders.Add(normalized);
		}

		return folders;
	}

	/// <summary>
	/// 把"材质名"展开成"候选全路径"：<b>每个名字 × 每个材质目录</b>。
	/// <para>
	/// 为什么不挑一个目录：引擎是"按顺序试着找"，所以同一个名字在 P2 / P3 / base 三个目录里
	/// 都可能命中，而内容是不同的材质。把候选路径全给出来，调用方才能做精确的"谁提供了它"判断，
	/// 也能按顺序决定优先生效的那一份。
	/// </para>
	/// <para>没有材质目录表的模型（老包）退化成"只有名字、目录为空"。</para>
	/// </summary>
	private static IReadOnlyList<SourceMaterialRef> ReadMaterialRefs(
		byte[] mdl,
		IReadOnlyList<string> names,
		List<SourceModelDiagnostic> diagnostics)
	{
		if (names.Count == 0) return [];
		var folders = ReadCdTextures(mdl, diagnostics);
		if (folders.Count == 0)
			return names.Select(name => new SourceMaterialRef(name, string.Empty, 0)).ToArray();

		var refs = new List<SourceMaterialRef>(names.Count * folders.Count);
		for (var folderIndex = 0; folderIndex < folders.Count; folderIndex++)
		{
			foreach (var name in names)
				refs.Add(new SourceMaterialRef(name, folders[folderIndex], folderIndex));
		}

		return refs;
	}

	/// <summary>
	/// 派生并施加占位骨名的命名空间。
	/// <para>
	/// 种子取 <c>模型名 + checksum + 每根骨的(名字, 父下标)</c>：同一份模型重复读得到同一个 token
	/// （重转同一份包不会变出新名字），不同模型几乎不可能撞。
	/// 用 6 字节摘要（12 个十六进制位），1000 个模型时碰撞概率约 1e-9。
	/// </para>
	/// </summary>
	private static IReadOnlyList<SourceBone> ApplyBoneNamespace(
		IReadOnlyList<SourceBone> bones, string name, int checksum)
	{
		var seed = new StringBuilder();
		seed.Append(name).Append('|').Append(checksum);
		foreach (var bone in bones)
			seed.Append('|').Append(bone.Index).Append(':').Append(bone.Name ?? "").Append('@').Append(bone.ParentIndex);
		var digest = SHA256.HashData(Encoding.UTF8.GetBytes(seed.ToString()));
		var token = "j" + Convert.ToHexString(digest, 0, 6).ToLowerInvariant();

		var result = new List<SourceBone>(bones.Count);
		foreach (var bone in bones)
			result.Add(bone with { Namespace = token });
		return result;
	}

	private static IReadOnlyList<SourceBone> ReadBones(byte[] mdl, List<SourceModelDiagnostic> diagnostics)
	{
		var count = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(BoneCountOffset));
		var offset = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(BoneOffsetOffset));
		if (count <= 0 || count > MaxBoneCount)
			throw new InvalidDataException($"MDL 骨骼数量异常：{count}。");
		if (offset <= 0 || offset + (count * BoneStride) > mdl.Length)
			throw new InvalidDataException($"MDL 骨骼数组越界：offset={offset} count={count}。");

		var bones = new List<SourceBone>(count);
		for (var index = 0; index < count; index++)
		{
			var entry = offset + (index * BoneStride);
			var nameIndex = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(entry));
			var parent = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(entry + 4));

			var raw = new float[12];
			for (var i = 0; i < 12; i++)
				raw[i] = BinaryPrimitives.ReadSingleLittleEndian(mdl.AsSpan(entry + BonePoseToBoneOffset + (i * 4)));

			var poseToBone = Mat4.FromSource3x4(raw);
			if (!poseToBone.TryInvert(out var worldBind))
			{
				worldBind = Mat4.Identity;
				diagnostics.Add(new SourceModelDiagnostic(
					"NonInvertibleBindMatrix",
					$"骨骼 {index} 的 poseToBone 不可逆，已按单位矩阵处理。"));
			}

			var name = ReadBoneName(mdl, entry, nameIndex, index, diagnostics);
			bones.Add(new SourceBone(index, name, parent, poseToBone, worldBind,
				ReadJiggleBone(mdl, entry, index, diagnostics)));
		}

		return bones;
	}

	/// <summary>
	/// 读骨骼名。名字读不出来是<b>常态</b>而不是异常：这些模型的 <c>sznameindex</c> 指向内嵌的
	/// SMD 文本，读到的是带换行和引号的段落，于是被判定为"没有名字"。父级下标不受影响，
	/// 所以层级结构仍然完整可用。
	/// </summary>
	private static string? ReadBoneName(
		byte[] mdl, int boneEntry, int nameIndex, int boneIndex, List<SourceModelDiagnostic> diagnostics)
	{
		if (nameIndex <= 0)
			return null;

		var raw = ReadCString(mdl, boneEntry + nameIndex, 128);
		if (raw is null)
		{
			diagnostics.Add(new SourceModelDiagnostic(
				"BoneNameOutOfRange", $"骨骼 {boneIndex} 的名字下标越界。"));
			return null;
		}

		if (raw.Length == 0 || !IsPlausibleBoneName(raw))
			return null;

		return raw;
	}

	private static bool IsPlausibleBoneName(string value)
	{
		foreach (var character in value)
		{
			var acceptable = character is '_' or '.' or '-'
				|| (character >= '0' && character <= '9')
				|| (character >= 'a' && character <= 'z')
				|| (character >= 'A' && character <= 'Z');
			if (!acceptable)
				return false;
		}

		return true;
	}

	private static SourceJiggleBone? ReadJiggleBone(
		byte[] mdl, int boneEntry, int boneIndex, List<SourceModelDiagnostic> diagnostics)
	{
		var procedureType = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(boneEntry + BoneProcTypeOffset));
		if (procedureType != ProcedureTypeJiggle)
			return null;

		// procindex 是相对"该骨骼结构体自身地址"的字节偏移，不是相对文件头。
		var procedureIndex = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(boneEntry + BoneProcIndexOffset));
		var block = boneEntry + procedureIndex;
		if (block < 0 || block + JiggleBlockLength > mdl.Length)
		{
			diagnostics.Add(new SourceModelDiagnostic(
				"JiggleParametersOutOfRange",
				$"骨骼 {boneIndex} 标记为 jiggle 但参数块越界（procindex={procedureIndex}）。"));
			return null;
		}

		var flags = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(block));
		Span<float> values = stackalloc float[JiggleParameterCount];
		for (var i = 0; i < JiggleParameterCount; i++)
			values[i] = BinaryPrimitives.ReadSingleLittleEndian(mdl.AsSpan(block + 4 + (i * 4)));

		return new SourceJiggleBone(
			flags,
			values[0], values[1], values[2], values[3], values[4], values[5], values[6], values[7],
			values[8], values[9], values[10], values[11], values[12], values[13], values[14], values[15],
			values[16], values[17], values[18], values[19], values[20], values[21], values[22], values[23],
			values[24], values[25], values[26], values[27], values[28]);
	}

	private static IReadOnlyList<string> ReadMaterialPaths(byte[] mdl, List<SourceModelDiagnostic> diagnostics)
	{
		var count = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(TextureCountOffset));
		var offset = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(TextureOffsetOffset));
		if (count <= 0 || count > MaxTextureCount || offset <= 0 || offset + (count * TextureStride) > mdl.Length)
		{
			if (count != 0)
			{
				diagnostics.Add(new SourceModelDiagnostic(
					"MaterialTableUnreadable", $"材质表读不出来：count={count} offset={offset}。"));
			}

			return [];
		}

		var paths = new List<string>(count);
		for (var index = 0; index < count; index++)
		{
			var entry = offset + (index * TextureStride);
			var nameIndex = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(entry));
			paths.Add(nameIndex > 0 ? ReadCString(mdl, entry + nameIndex, 260) ?? string.Empty : string.Empty);
		}

		return paths;
	}

	private static IReadOnlyList<SourceBodyPart> ReadBodyParts(byte[] mdl, List<SourceModelDiagnostic> diagnostics)
	{
		var bodyPartCount = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(BodyPartCountOffset));
		var bodyPartOffset = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(BodyPartOffsetOffset));
		if (bodyPartCount <= 0 || bodyPartCount > MaxBodyPartCount)
			throw new InvalidDataException($"MDL bodypart 数量异常：{bodyPartCount}。");
		if (bodyPartOffset <= 0 || bodyPartOffset + (bodyPartCount * BodyPartStride) > mdl.Length)
			throw new InvalidDataException($"MDL bodypart 数组越界：offset={bodyPartOffset} count={bodyPartCount}。");

		var bodyParts = new List<SourceBodyPart>(bodyPartCount);
		for (var bodyPartIndex = 0; bodyPartIndex < bodyPartCount; bodyPartIndex++)
		{
			var entry = bodyPartOffset + (bodyPartIndex * BodyPartStride);
			var nameIndex = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(entry));
			var modelCount = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(entry + 4));
			// modelindex 是相对本结构体自身地址的偏移。
			var modelIndex = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(entry + 12));

			var bodyPartName = nameIndex > 0
				? ReadCString(mdl, entry + nameIndex, 64) ?? $"bodypart_{bodyPartIndex}"
				: $"bodypart_{bodyPartIndex}";

			if (modelCount < 0 || modelCount > MaxModelCountPerBodyPart)
			{
				diagnostics.Add(new SourceModelDiagnostic(
					"BodyPartModelCountInvalid", $"bodypart {bodyPartName} 的 model 数量异常：{modelCount}。"));
				bodyParts.Add(new SourceBodyPart(bodyPartName, []));
				continue;
			}

			var models = new List<SourceBodyPartModel>(modelCount);
			if (modelCount > 0)
			{
				var modelStart = entry + modelIndex;
				if (modelStart < 0 || modelStart + (modelCount * ModelStride) > mdl.Length)
				{
					diagnostics.Add(new SourceModelDiagnostic(
						"BodyPartModelsOutOfRange", $"bodypart {bodyPartName} 的 model 数组越界。"));
					bodyParts.Add(new SourceBodyPart(bodyPartName, []));
					continue;
				}

				for (var modelSlot = 0; modelSlot < modelCount; modelSlot++)
					models.Add(ReadBodyPartModel(mdl, modelStart + (modelSlot * ModelStride), bodyPartName, diagnostics));
			}

			bodyParts.Add(new SourceBodyPart(bodyPartName, models));
		}

		return bodyParts;
	}

	private static SourceBodyPartModel ReadBodyPartModel(
		byte[] mdl, int entry, string bodyPartName, List<SourceModelDiagnostic> diagnostics)
	{
		var name = ReadCString(mdl, entry, NameLength) ?? string.Empty;
		if (name.Length == 0)
			name = $"model@{entry}";

		var meshCount = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(entry + 72));
		var meshIndex = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(entry + 76));
		var vertexCount = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(entry + 80));
		var vertexIndex = BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(entry + 84));

		if (vertexCount < 0 || meshCount < 0 || meshCount > MaxMeshCountPerModel)
		{
			diagnostics.Add(new SourceModelDiagnostic(
				"ModelCountsInvalid", $"{bodyPartName}/{name} 的 mesh 或顶点数量异常。"));
			return new SourceBodyPartModel(name, 0, 0, []);
		}

		if (vertexIndex < 0 || vertexIndex % VertexStride != 0)
		{
			// 不是 48 的倍数就无法换算成 VVD 的顶点下标，继续下去只会产出错位的几何。
			diagnostics.Add(new SourceModelDiagnostic(
				"ModelVertexIndexMisaligned",
				$"{bodyPartName}/{name} 的 vertexindex={vertexIndex} 不是 {VertexStride} 的倍数，已跳过该 model。"));
			return new SourceBodyPartModel(name, 0, 0, []);
		}

		var meshes = new List<SourceMesh>(meshCount);
		if (meshCount > 0)
		{
			var meshStart = entry + meshIndex;
			if (meshStart < 0 || meshStart + (meshCount * MeshStride) > mdl.Length)
			{
				diagnostics.Add(new SourceModelDiagnostic(
					"ModelMeshesOutOfRange", $"{bodyPartName}/{name} 的 mesh 数组越界。"));
				return new SourceBodyPartModel(name, 0, 0, []);
			}

			for (var meshSlot = 0; meshSlot < meshCount; meshSlot++)
			{
				var meshEntry = meshStart + (meshSlot * MeshStride);
				meshes.Add(new SourceMesh(
					BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(meshEntry)),
					BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(meshEntry + 8)),
					BinaryPrimitives.ReadInt32LittleEndian(mdl.AsSpan(meshEntry + 12))));
			}
		}

		return new SourceBodyPartModel(name, vertexCount, vertexIndex / VertexStride, meshes);
	}

	/// <summary>
	/// 读一个以 NUL 结尾的字符串；起始下标越界或找不到结尾都返回 <c>null</c>。
	/// 与"读到空串"区分开：空串是"这里确实没有名字"，<c>null</c> 是"下标本身有问题"。
	/// <para>
	/// 按 <b>UTF-8</b> 解码而不是 ASCII：模型的 bodypart / model 名常带作者的中文标注
	/// （实测例如 <c>裙Dress_Skirt</c>、<c>猫耳CatEars</c>、<c>厚底高跟platform shoes</c>），
	/// 用 ASCII 解会把它们变成一串 <c>?</c>。
	/// </para>
	/// </summary>
	private static string? ReadCString(byte[] buffer, int start, int limit)
	{
		if (start <= 0 || start >= buffer.Length)
			return null;

		var end = Array.IndexOf(buffer, (byte)0, start, Math.Min(limit, buffer.Length - start));
		if (end < 0)
			return null;

		return Encoding.UTF8.GetString(buffer, start, end - start);
	}
}
