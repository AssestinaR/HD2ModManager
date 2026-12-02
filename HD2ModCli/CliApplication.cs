using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using HD2ModAdaptation.PatchReconstruction.UnitMesh.Canonical;
using HD2ModCore.Application;
using AdaptationAssetKey = HD2ModAdaptation.PatchReconstruction.AssetKey;
using HD2ModCore.Domain;
using HD2ModCore.Infrastructure;
using HD2SourceModel;
using HD2SourceMigration.Retarget;
using HD2SourceMigration.Segmentation;
using HD2SourceMigration.VpkConversion;
using Segmentation = HD2SourceMigration.Segmentation;

namespace HD2ModCli;

public static class CliApplication
{
	/// <summary>
	/// 当前这份 <c>hd2mod</c> 的构建时间戳（取运行中程序集文件的最后写入时间，UTC ISO-8601）。
	/// <para>
	/// **用途只有一个：判断"某份产物是不是旧代码做的"。** 写进每份转换报告的
	/// <c>conversion.toolStamp</c> 里，之后拿它和"现在的"戳比一比就知道要不要重构建。
	/// </para>
	/// <para>
	/// 为什么不手工维护一个版本号：那种号会忘记改，而忘记改的后果正好是这条判据失效。
	/// 文件时间是构建系统自己写的，永远不会忘记。
	/// </para>
	/// </summary>
	public static readonly Lazy<string?> CliBuildStamp = new(() =>
	{
		try
		{
			var path = Environment.ProcessPath;
			if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
				return null;
			return File.GetLastWriteTimeUtc(path).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
		{
			return null;
		}
	});

	public static async Task<int> RunAsync(string[] args)
	{
		CliInvocation? invocation = null;
		try
		{
			invocation = CliArgumentParser.Parse(args);
			return await DispatchAsync(invocation).ConfigureAwait(false);
		}
		catch (CliUserException exception)
		{
			WriteError(invocation?.Options.Json == true || args.Any(argument => string.Equals(argument, "--json", StringComparison.OrdinalIgnoreCase)), exception.Code, exception.Message);
			return 2;
		}
		catch (OperationCanceledException)
		{
			WriteError(invocation?.Options.Json == true || args.Any(argument => string.Equals(argument, "--json", StringComparison.OrdinalIgnoreCase)), "Cancelled", "命令已取消。");
			return 130;
		}
		catch (Exception exception)
		{
			// 未处理错误默认只给一句话；设了 HD2MOD_DEBUG=1 时把完整堆栈也打到 stderr。
			// 没有它，"The given key 'spine1' was not present in the dictionary" 这种
			// 与业务毫无关系的错只能靠猜是哪一行。
			if (Environment.GetEnvironmentVariable("HD2MOD_DEBUG") is { Length: > 0 })
				Console.Error.WriteLine(exception.ToString());
			WriteError(invocation?.Options.Json == true || args.Any(argument => string.Equals(argument, "--json", StringComparison.OrdinalIgnoreCase)), "UnhandledError", exception.Message);
			return 1;
		}
	}

	private static async Task<int> DispatchAsync(CliInvocation invocation)
	{
		var command = invocation.Command.Select(value => value.Trim().ToLowerInvariant()).ToArray();
		var addToProfileSupported = (command.Length == 3 && command[0] == "import" && command[1] == "plan")
			|| (command.Length >= 4 && command[0] == "import" && command[1] == "batch" && command[2] == "plan");
		if (!string.IsNullOrWhiteSpace(invocation.Options.AddToProfile) && !addToProfileSupported)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"--add-to-profile 仅可用于 import plan 或 import batch plan；它会被固定在计划中，并在 validate/apply 时重新校验。");
		}
		if ((invocation.Options.Limit is not null
			|| !string.IsNullOrWhiteSpace(invocation.Options.Cursor)
			|| invocation.Options.WithEffective
			|| invocation.Options.OnlyCompetition)
			&& (command.Length == 0 || command[0] != "gamedata"))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"--limit、--cursor、--with-effective 与 --only-competition 仅适用于 gamedata 只读查询。 ");
		}
		if (!string.IsNullOrWhiteSpace(invocation.Options.RegistryRoot)
			&& (command.Length == 0 || command[0] is not ("armor-registry" or "wardrobe")))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"--registry-root 仅适用于 armor-registry 与 wardrobe 命令。");
		}
		if (Matches(command, "help"))
		{
			EnsureNoExplicitOutput(invocation.Options);
			Emit(invocation.Options, new { command = "hd2mod", help = HelpText }, () => HelpText);
			return 0;
		}
		if (Matches(command, "version"))
		{
			EnsureNoExplicitOutput(invocation.Options);
			var version = GetVersion();
			Emit(invocation.Options, new { command = "hd2mod", version, protocolVersion = CliProjections.ProtocolVersion }, () => $"hd2mod {version}（协议 {CliProjections.ProtocolVersion}）");
			return 0;
		}
		if (Matches(command, "capabilities"))
		{
			EnsureNoExplicitOutput(invocation.Options);
			Emit(invocation.Options, CliProjections.CreateCapabilities(), () => "当前 CLI 支持安全导入，以及经显式确认的 Mod 元数据与 Option 管理。请使用 capabilities --json 获取完整机器可读能力清单。");
			return 0;
		}
		if (Matches(command, "game", "locate"))
		{
			EnsureNoExplicitOutput(invocation.Options);
			var workspace = CliWorkspace.Open(invocation.Options);
			var location = CoreServices.CreateGameDataLocator().Locate();
			Emit(invocation.Options, CliProjections.CreateGameLocate(workspace, location), () => FormatGameLocate(workspace, location));
			return 0;
		}
		// repair library-snapshot —— 库快照坏了时的重建路径。
		//
		// 它刻意**不经过 LoadLibraryAsync**：库坏了才需要它，那条路会先抛异常。
		// repair index —— 把 plan → validate → apply 三步收成一条。
		if (Matches(command, "repair", "index"))
		{
			EnsureRepairOptions(invocation.Options, "repair index");
			var repairIndexWorkspace = CliWorkspace.Open(invocation.Options);
			var repaired = await CliRepairIndex.RunAsync(repairIndexWorkspace).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = repaired.Ok, repair = repaired },
				() => repaired.Ok
					? $"索引已重建：基础索引当前={repaired.BaseIndexCurrent}；Unit 部位事实当前={repaired.AdvancedEquipmentFactsCurrent}。"
					: $"索引重建未完成：{string.Join("；", repaired.Diagnostics)}");
			return repaired.Ok ? 0 : 2;
		}
		if (Matches(command, "repair", "library-snapshot"))
		{
			// **默认预演**：这条命令会重写节点 id，而它又恰恰是"库已经坏了"时的最后手段 ——
			// "想先看看会变成什么样"不该本身就有代价。--confirm 才写。
			EnsureRepairOptions(invocation.Options, "repair library-snapshot", requireConfirm: false);
			var repairWorkspace = CliWorkspace.Open(invocation.Options);
			var repair = await CliLibrarySnapshotRepair.RunAsync(repairWorkspace, invocation.Options.Confirm)
				.ConfigureAwait(false);
			Emit(invocation.Options, new { ok = repair.Ok, repair }, () =>
				(repair.Written
					? $"已从磁盘重建 library.json：{repair.SnapshotNodeCount} → {repair.NodeCount} 个 Mod。"
					: $"预演（**未写盘**）：library.json 会从 {repair.SnapshotNodeCount} → {repair.NodeCount} 个 Mod。"
						+ "核对下面的 wouldReassignIds 之后再带 --confirm 重跑。")
				+ $"\n路径：{repair.LibraryPath}"
				+ $"\n救回的 id：{repair.RecoveredNodeCount} 个；会换新 id 的 Mod：{repair.WouldReassignIds} 个"
				+ (repair.Reassignments.Count == 0
					? string.Empty
					: "\n" + string.Join("\n", repair.Reassignments.Select(line => "  · " + line)))
				+ "\nprofiles.json 未被触碰。" + repair.NextStep);
			return repair.Ok ? 0 : 2;
		}
		if (Matches(command, "library", "cleanup"))
		{
			EnsureLibraryCleanupOptions(invocation.Options);
			var (workspace, cleanupState) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			var root = workspace.LibraryRoot
				?? throw new CliUserException("LibraryNotConfigured", "请用 --library 指定 Mod 库。");
			var entries = CliLibraryCleanup.Scan(root);
			var result = invocation.Options.Confirm
				? CliLibraryCleanup.Apply(root, entries, cleanupState.Snapshot)
				: new CliLibraryCleanupResult(false, entries.Sum(entry => entry.Bytes), entries.Count, entries, Array.Empty<string>());

			// 顺手收掉"折并/删除之后留下的空壳目录"。判据用的是与 GUI 库同步**同一个**服务：
			// 未被库引用、且里面不含任何载荷或外部安装文件。两处各写一份判据迟早会不一致。
			var emptyFolders = CliLibraryCleanup.RemovedResidualFolders;
			Emit(invocation.Options,
				new { ok = result.Failures.Count == 0, cleanup = result, residualFoldersRemoved = emptyFolders },
				() => FormatLibraryCleanup(result, emptyFolders));
			return result.Failures.Count == 0 ? 0 : 2;
		}
		// library adopt —— 把库根下「归档躺在子目录里」的外部包按导入链路收编。
		//
		// 这些目录来自别的 mod manager（包名/manifest.json + 包名/选项/patch）。重扫只读
		// 节点根与 sectional/，看不见子目录里的 patch，于是它们一直躺在库里却不进库，
		// 而且**没有任何日志**。默认只列候选、不写盘；--confirm 才真的导入。
		if (Matches(command, "library", "adopt"))
		{
			EnsureLibraryAdoptOptions(invocation.Options);
			var (adoptWorkspace, adoptState) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			var adoptRoot = adoptWorkspace.LibraryRoot
				?? throw new CliUserException("LibraryNotConfigured", "请用 --library 指定 Mod 库。");
			var adoptCandidates = ExternalPackageAdoptionPlanner.Plan(
				adoptRoot,
				adoptState.Snapshot.Nodes.Values.Select(node => node.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase));
			if (!invocation.Options.Confirm)
			{
				Emit(invocation.Options,
					new
					{
						ok = true,
						library = adoptRoot,
						adoptable = adoptCandidates.Count(candidate => candidate.IsAdoptable),
						candidates = adoptCandidates,
					},
					() => FormatLibraryAdopt(adoptRoot, adoptCandidates));
				return 0;
			}

			var adoptPaths = new StoragePaths(
				adoptWorkspace.ManagerRoot ?? Directory.GetCurrentDirectory(),
				adoptRoot);
			await using var adoptReader = CoreServices.CreateModInformationReader();
			await using var adoptInformationCenter = CoreServices.CreateModInformationCenter(adoptPaths, adoptReader);
			var adoptImporter = CoreServices.CreateModLibraryImporter(adoptPaths, adoptInformationCenter, adoptReader);
			var adoptService = CoreServices.CreateExternalPackageAdoptionService(adoptPaths, adoptImporter);
			var adoption = await adoptService.AdoptAsync(adoptState.Snapshot, adoptRoot).ConfigureAwait(false);
			Emit(invocation.Options,
				new
				{
					ok = adoption.Outcomes.All(outcome => outcome.Status != ExternalPackageAdoptionStatus.Failed),
					library = adoptRoot,
					adopted = adoption.Outcomes.Count(outcome => outcome.Status == ExternalPackageAdoptionStatus.Adopted),
					queued = adoption.Outcomes.Count(outcome => outcome.Status == ExternalPackageAdoptionStatus.Queued),
					failed = adoption.Outcomes.Count(outcome => outcome.Status == ExternalPackageAdoptionStatus.Failed),
					notes = adoption.Notes,
					outcomes = adoption.Outcomes,
				},
				() => FormatLibraryAdoption(adoptRoot, adoption));
			return adoption.Outcomes.Any(outcome => outcome.Status == ExternalPackageAdoptionStatus.Failed) ? 2 : 0;
		}
		// settings get [key] / settings set <key> <value>
		//
		// 有些开关只在这个文件里（真映射模式、物理模式），平时只能通过界面改。
		// 没有 GUI 的场合，agent 能诊断出"开关是 2"却改不了——这条补上。
		if (command.Length is 2 or 3 && command[0] == "settings" && command[1] == "get")
		{
			EnsureNoExplicitOutput(invocation.Options);
			var settingsWorkspace = CliWorkspace.Open(invocation.Options);
			var path = CliSettings.ResolvePath(settingsWorkspace);
			var document = CliSettings.TryRead(path);
			if (document is null)
				throw new CliUserException("SettingsUnreadable", $"读不到管理器设置：{path}");
			if (command.Length == 3)
			{
				if (!CliSettings.TryGet(document, command[2], out var value))
					throw new CliUserException("SettingsKeyMissing", $"设置里没有 {command[2]}。");
				// 回显文件里的真实写法，而不是用户敲的写法：大小写不敏感查找，但报告要准。
				var actualKey = document
					.Select(pair => pair.Key)
					.FirstOrDefault(name => string.Equals(name, command[2], StringComparison.OrdinalIgnoreCase))
					?? command[2];
				Emit(invocation.Options,
					new { ok = true, key = actualKey, value = value?.ToJsonString() },
					() => $"{actualKey} = {value?.ToJsonString() ?? "(null)"}");
			}
			else
			{
				Emit(invocation.Options, new { ok = true, path, settings = document }, () => document.ToJsonString());
			}
			return 0;
		}
		if (command.Length == 4 && command[0] == "settings" && command[1] == "set")
		{
			EnsureSettingsSetOptions(invocation.Options);
			var settingsWorkspace = CliWorkspace.Open(invocation.Options);
			var path = CliSettings.ResolvePath(settingsWorkspace);
			var document = CliSettings.TryRead(path) ?? new System.Text.Json.Nodes.JsonObject();
			var writtenKey = CliSettings.Set(document, command[2], command[3]);
			var settingsError = CliSettings.TryWrite(path, document);
			if (settingsError is not null)
				throw new CliUserException("SettingsWriteFailed", $"写不进设置文件：{path}（{settingsError}）");
			CliSettings.TryGet(document, writtenKey, out var written);
			Emit(invocation.Options,
				new { ok = true, path, key = writtenKey, value = written?.ToJsonString() },
				() => $"{writtenKey} = {written?.ToJsonString() ?? "(null)"}\n路径：{path}\n其它设置原样保留。重启管理器后生效。");
			return 0;
		}
		if (Matches(command, "doctor"))
		{
			EnsureNoExplicitOutput(invocation.Options);
			var workspace = CliWorkspace.Open(invocation.Options);
			var report = await CliDoctor.BuildAsync(workspace).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = report.IsHealthy, doctor = report },
				() => FormatDoctor(report));
			return report.IsHealthy ? 0 : 2;
		}
		if (Matches(command, "status"))
		{
			EnsureNoExplicitOutput(invocation.Options);
			var workspace = CliWorkspace.Open(invocation.Options);
			Emit(invocation.Options, CliProjections.CreateStatus(workspace), () => FormatStatus(workspace));
			return 0;
		}
		// custom-model rename <mod> <名字>
		//
		// 为什么必须有这条：名字存在 Mod 自己的 `custom-model.json` 里，而重构建拿它当输入。
		// 用 `custom-model convert` 去"改名"会**重造 unit id**——已有映射当场全废。
		// 这个陷阱在双面评估里被点名过，所以给一条只改 name、不碰任何 id 的路。
		if (command.Length == 4 && command[0] == "custom-model" && command[1] == "rename")
		{
			EnsureNoExplicitOutput(invocation.Options);
			var (renameWorkspace, renameState) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			var renameRoot = renameWorkspace.LibraryRoot
				?? throw new CliUserException("LibraryNotConfigured", "请用 --library 指定 Mod 库。");
			var target = CliProjections.ResolveMod(renameState.Snapshot.Nodes, invocation.Command[2]);
			var newName = invocation.Command[3].Trim();
			var key = VpkCustomModelFile.TryReadKey(Path.Combine(renameRoot, target.RelativePath));
			if (key is null)
				throw new CliUserException("CustomModelMissing",
					$"{target.Metadata.Name} 没有登记素体（custom-model.json 里没有 key），没有可改的名字。");
			var renamed = VpkCustomModelFile.TryRenameOwned(renameRoot, key, newName);
			Emit(invocation.Options,
				new { ok = renamed, customModel = new { key, name = renamed ? newName : (string?)null } },
				() => renamed
					? $"已把素体 {key} 改名为「{newName}」。unit id 与件表原样未动。"
					: $"改名失败：没能写入持有素体 {key} 的那份 custom-model.json（它是只读的？）。");
			return renamed ? 0 : 2;
		}
		if (command.Length >= 3 && command[0] == "custom-model" && command[1] is "inspect" or "convert")
		{
			var convert = command[1] == "convert";
			if (command.Length != (convert ? 5 : 3))
				throw new CliUserException("InvalidArguments", "custom-model inspect <mod>；custom-model convert <mod> <archive> <name> --output <目录> --confirm");
			if (convert && !invocation.Options.Confirm)
				throw new CliUserException("ConfirmationRequired", "转换会输出新 Patch 并在当前 Mod 库登记素体，请指定 --confirm。");
			var workspace = CliWorkspace.Open(invocation.Options);
			if (workspace.ManagerRoot is null || workspace.LibraryRoot is null || workspace.GameDataRoot is null)
				throw new CliUserException("WorkspaceRequired", "请指定 --manager-root、--library 和 --game-data。");
			var state = await workspace.LoadLibraryAsync();
			var source = CliProjections.ResolveMod(state.Snapshot.Nodes, invocation.Command[2]);
			var paths = new StoragePaths(workspace.ManagerRoot, workspace.LibraryRoot);
			await using var reader = CoreServices.CreateModInformationReader();
			var facts = await CoreServices.CreateDirectModEquipmentSourceFactsReader(paths, reader).ReadAsync(
				source, workspace.LibraryRoot,
				new ModInformationRequest(ModInformationKind.AssetInventory, "CustomModelConversion",
					Context: ModInformationRequestContext.Create(ModInformationCacheScope.None, operationName: "CustomModelConversion"))
				{ Property = ModInformationPropertyKind.UnitPartMapping });
			var converter = new CustomModelConversionService(paths, reader);
			if (!convert)
			{
				EnsureNoExplicitOutput(invocation.Options);
				var sources = await converter.InspectAsync(facts);
				Emit(invocation.Options, new { ok = true, sources }, () => string.Join(Environment.NewLine,
					sources.Select(item => $"{item.ArchiveId}  {item.DisplayName}  {item.Parts.Select(p => p.UnitAssetKey).Distinct().Count()} Units")));
			}
			else
			{
				var result = await converter.GenerateAsync(facts, invocation.Command[3].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), invocation.Command[4],
					RequireOutput(invocation.Options, "custom-model convert"), workspace.GameDataRoot);
				Emit(invocation.Options, new { ok = true, result }, () => $"已生成并登记素体：{result.OutputDirectory}");
			}
			return 0;
		}
		// custom-model sectional plan|apply <mod> <archive[,archive]> <name>
		//
		// 与上面的 convert 是同一条链，只多一步拆件：产出「7 标准槽 × 身形」的 section 组，
		// 并且**总是导入库**（没有"只导出"这条路）。plan 也真的会生成一遍产物 ——
		// 拆件必须先有换甲产物才谈得上规划 —— 但跑完把产物和素体登记一起撤掉。
		if (command.Length >= 3 && command[0] == "custom-model" && command[1] == "sectional")
		{
			// 参数校验放在这里而不是靠"长度不匹配就落到 UnknownCommand"：
			// 那样用户少打一个参数会收到"不支持的命令"，看不出是自己少写了东西。
			const string sectionalUsage = "custom-model sectional plan|apply <mod> <archive[,archive]> <name>[ --confirm]";
			if (command.Length != 6)
				throw new CliUserException("InvalidArguments", $"用法：{sectionalUsage}");
			if (command[2] is not ("plan" or "apply"))
				throw new CliUserException("InvalidArguments", $"第二个参数只能是 plan 或 apply。用法：{sectionalUsage}");
			return await CliCustomModelSectional.RunAsync(
				invocation, command[2] == "apply", (json, human) => Emit(invocation.Options, json, human), CancellationToken.None)
				.ConfigureAwait(false);
		}
		if (command.Length >= 1 && command[0] == "wardrobe")
		if (command.Length >= 1 && command[0] == "wardrobe")
		{
			// 只剩 `wardrobe sections`（从 patch 现算映射表）。刻意走独立文件（CliWardrobe）。
			//
			// compile / validate / project 已于 2026-11-04 移除：它们产出的 wardrobe.masks
			// 只有一段运行时读它，而那段 Lua 在本版引擎上 require('ffi') 失败、加载即退出；
			// 管理器也从来没有写过这份文件。详见 notes/sectional-branch-status-20261104.md。
			if (command.Length == 3 && command[1] == "sections")
				return await CliWardrobe.RunSectionsAsync(invocation, CancellationToken.None).ConfigureAwait(false);
			throw new CliUserException(
				"InvalidArguments",
				"wardrobe 子命令只剩一个：wardrobe sections <patch> --output <sections.json>。"
				+ "（compile / validate / project 已移除：它们产出的 wardrobe.masks 没有任何在役的消费者。）");
		}
		if (Matches(command, "armor-registry", "status"))
		{
			EnsureArmorRegistryReadOptions(invocation.Options, "armor-registry status");
			var root = CliArmorRegistryProtocol.ResolveRegistryRoot(invocation.Options.RegistryRoot);
			var status = await CliArmorRegistryProtocol.ReadStatusAsync(root).ConfigureAwait(false);
			Emit(
				invocation.Options,
				new { ok = true, armorRegistry = status },
				() => $"护甲注册运行时状态目录：{root}");
			return 0;
		}
		if (Matches(command, "armor-registry", "show"))
		{
			EnsureArmorRegistryReadOptions(invocation.Options, "armor-registry show");
			var root = CliArmorRegistryProtocol.ResolveRegistryRoot(invocation.Options.RegistryRoot);
			var document = await CliArmorRegistryProtocol.ReadProtocolAsync(root, allowMissing: false).ConfigureAwait(false);
			Emit(
				invocation.Options,
				new
				{
					ok = true,
					registryRoot = root,
					protocolPath = Path.Combine(root, CliArmorRegistryProtocol.ProtocolFileName),
					protocol = document,
				},
				() => $"护甲注册协议 revision={document.Revision}，enabled={document.Enabled}，映射 {document.Mappings.Count} 条。");
			return 0;
		}
		if (command.Length == 3 && command[0] == "armor-registry" && command[1] == "plan")
		{
			EnsureArmorRegistryPlanOptions(invocation.Options);
			var output = RequireOutput(invocation.Options, "armor-registry plan");
			var root = CliArmorRegistryProtocol.ResolveRegistryRoot(invocation.Options.RegistryRoot);
			var plan = await CliArmorRegistryProtocol.BuildPlanAsync(invocation.Command[2], root).ConfigureAwait(false);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(plan), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(
				invocation.Options,
				new
				{
					ok = true,
					output = Path.GetFullPath(output),
					plan = new
					{
						plan.Schema,
						plan.RegistryRoot,
						plan.InputFingerprint,
						plan.Desired,
					},
				},
				() => $"已导出护甲注册计划：{Path.GetFullPath(output)}");
			return 0;
		}
		if (Matches(command, "armor-registry", "validate"))
		{
			EnsureArmorRegistryValidateOptions(invocation.Options);
			var plan = await CliArmorRegistryProtocol.ReadPlanAsync(RequireArmorRegistryPlan(invocation.Options)).ConfigureAwait(false);
			var validation = await CliArmorRegistryProtocol.ValidateAsync(plan, invocation.Options.RegistryRoot).ConfigureAwait(false);
			Emit(
				invocation.Options,
				new { ok = validation.IsValid, validation },
				() => validation.IsValid
					? $"护甲注册计划状态：{validation.Status}。"
					: $"护甲注册计划已失效：{string.Join("；", validation.Diagnostics.Select(item => item.Message))}");
			return validation.IsValid ? 0 : 2;
		}
		// armor-registry restore —— 把上一次 apply 之前的那份协议放回去。
		//
		// 协议本身是用户输入（几十条映射），而它只有一份：写坏了 `show` 都读不出来，
		// 备份里也只有 dl_bin 原件、没有协议。这条补上"退回去"的能力。
		if (Matches(command, "armor-registry", "restore"))
		{
			EnsureArmorRegistryApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException(
					"ArmorRegistryRestoreConfirmationRequired",
					"armor-registry restore 会用备份覆盖当前协议；请显式传入 --confirm。");
			var restored = await CliArmorRegistryProtocol
				.RestoreAsync(invocation.Options.RegistryRoot)
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, execution = restored },
				() => $"已回滚协议：{restored.ProtocolPath}（revision {restored.Revision}，{restored.ActiveMappingCount} 条映射）。重启游戏后生效。");
			return 0;
		}
		if (Matches(command, "armor-registry", "apply"))
		{
			EnsureArmorRegistryApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException(
					"ArmorRegistryApplyConfirmationRequired",
					"armor-registry apply 会原子替换外置护甲注册协议并触发运行时热更新；请审阅计划后显式传入 --confirm。");
			var plan = await CliArmorRegistryProtocol.ReadPlanAsync(RequireArmorRegistryPlan(invocation.Options)).ConfigureAwait(false);
			var execution = await CliArmorRegistryProtocol.ApplyAsync(plan, invocation.Options.RegistryRoot, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(
				invocation.Options,
				new { ok = execution.Success, execution },
				() => $"护甲注册协议状态：{execution.Status}，revision={execution.Revision}，活动映射 {execution.ActiveMappingCount} 条。"
				+ (execution.DataMappingWritten == true
					? $" 真映射：换 {execution.DataMappingReplaced} 格、隐藏 {execution.DataMappingHidden} 格。"
					: string.Empty)
				+ (string.IsNullOrWhiteSpace(execution.DataMappingMessage) ? string.Empty : " " + execution.DataMappingMessage));
			return execution.Success ? 0 : 2;
		}
		if (Matches(command, "assets", "metadata", "inspect"))
		{
			EnsureAssetMetadataInspectOptions(invocation.Options);
			var inspection = await CliAssetMetadataPlanArtifacts
				.InspectAsync(CliWorkspace.Open(invocation.Options))
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = inspection.IsReady, metadata = CreateAssetMetadataInspectionProjection(inspection) },
				() => FormatAssetMetadataInspection(inspection));
			return inspection.IsReady ? 0 : 2;
		}
		if ((command.Length == 3 || command.Length == 4)
			&& command[0] == "assets" && command[1] == "metadata" && command[2] == "plan")
		{
			EnsureAssetMetadataPlanOptions(invocation.Options);
			var output = RequireOutput(invocation.Options, "assets metadata plan");
			var build = await CliAssetMetadataPlanArtifacts
				.BuildAsync(CliWorkspace.Open(invocation.Options), command.Length == 4 ? invocation.Command[3] : null, output, invocation.Options.Overwrite)
				.ConfigureAwait(false);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(build.Document), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, output = Path.GetFullPath(output), metadata = CreateAssetMetadataPlanProjection(build.Document) },
				() => FormatAssetMetadataPlan(build.Document, Path.GetFullPath(output)));
			return build.Document.IsReady ? 0 : 2;
		}
		if (Matches(command, "assets", "metadata", "validate"))
		{
			EnsureAssetMetadataValidateOptions(invocation.Options);
			var document = await CliAssetMetadataPlanArtifacts.ReadDocumentAsync(RequireAssetMetadataPlan(invocation.Options)).ConfigureAwait(false);
			var validation = await CliAssetMetadataPlanArtifacts.ValidateAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = validation.IsValid, validation = CreateAssetMetadataValidationProjection(validation) },
				() => FormatAssetMetadataValidation(validation));
			return validation.IsValid ? 0 : 2;
		}
		if (Matches(command, "assets", "metadata", "apply"))
		{
			EnsureAssetMetadataApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException("AssetMetadataApplyConfirmationRequired", "assets metadata apply 会替换管理器缓存的在线资产元数据并更新最后检查时间；请在人工确认后显式传入 --confirm。 ");
			var document = await CliAssetMetadataPlanArtifacts.ReadDocumentAsync(RequireAssetMetadataPlan(invocation.Options)).ConfigureAwait(false);
			var execution = await CliAssetMetadataExecutor.ApplyAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = execution.Success, execution = CreateAssetMetadataExecutionProjection(execution) },
				() => FormatAssetMetadataExecution(execution));
			return execution.Success ? 0 : 2;
		}
		if (Matches(command, "gamedata", "status"))
		{
			EnsureGameDataReadOnlyOptions(invocation.Options, "gamedata status");
			var inspection = await CliGameDataInspection.BuildIndexAsync(CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = inspection.IsReady, inspection = CreateGameDataIndexProjection(inspection) },
				() => FormatGameDataIndex(inspection));
			return inspection.IsReady ? 0 : 2;
		}
		if (Matches(command, "gamedata", "archive", "list"))
		{
			EnsureGameDataReadOnlyOptions(invocation.Options, "gamedata archive list", allowPaging: true);
			var inspection = await CliGameDataInspection.ListArchivesAsync(CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = inspection.IsReady, archives = CreateGameDataArchiveListProjection(inspection, invocation.Options) },
				() => FormatGameDataArchiveList(inspection));
			return inspection.IsReady ? 0 : 2;
		}
		if (command.Length == 4 && command[0] == "gamedata" && command[1] == "archive" && command[2] == "show")
		{
			EnsureGameDataReadOnlyOptions(invocation.Options, "gamedata archive show", allowPaging: true, allowWithEffective: true);
			var workspace = CliWorkspace.Open(invocation.Options);
			var inspection = await CliGameDataInspection.ShowArchiveAsync(workspace, invocation.Command[3]).ConfigureAwait(false);
			var overrides = invocation.Options.WithEffective
				? await CliGameDataInspection.InspectOverridesAsync(workspace).ConfigureAwait(false)
				: null;
			var ready = inspection.IsReady && (overrides?.IsReadable ?? true);
			Emit(invocation.Options,
				new { ok = ready, archive = CreateGameDataArchiveDetailsProjection(inspection, invocation.Options, overrides) },
				() => FormatGameDataArchiveDetails(inspection));
			return ready ? 0 : 2;
		}
		if (command.Length >= 3 && command[0] == "gamedata" && command[1] == "asset" && command[2] == "find")
		{
			EnsureGameDataReadOnlyOptions(invocation.Options, "gamedata asset find");
			var inspection = await CliGameDataInspection.FindAssetsAsync(CliWorkspace.Open(invocation.Options), invocation.Command.Skip(3).ToArray()).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = inspection.IsReady, assets = CreateGameDataAssetLookupProjection(inspection) },
				() => FormatGameDataAssetLookup(inspection));
			return inspection.IsReady ? 0 : 2;
		}
		if (Matches(command, "gamedata", "deployment", "inspect"))
		{
			EnsureGameDataReadOnlyOptions(invocation.Options, "gamedata deployment inspect");
			var inspection = await CliGameDataInspection.InspectDeploymentAsync(CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = inspection.IsReadable, overrides = CreateGameDataOverrideStatusProjection(inspection) },
				() => FormatGameDataOverrideStatus(inspection));
			return inspection.IsReadable ? 0 : 2;
		}
		if (Matches(command, "gamedata", "override", "status"))
		{
			EnsureGameDataReadOnlyOptions(invocation.Options, "gamedata override status");
			var inspection = await CliGameDataInspection.InspectOverridesAsync(CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = inspection.IsReadable, overrides = CreateGameDataOverrideStatusProjection(inspection) },
				() => FormatGameDataOverrideStatus(inspection));
			return inspection.IsReadable ? 0 : 2;
		}
		if (Matches(command, "gamedata", "override", "list"))
		{
			EnsureGameDataReadOnlyOptions(invocation.Options, "gamedata override list", allowPaging: true, allowOnlyCompetition: true);
			var inspection = await CliGameDataInspection.InspectOverridesAsync(CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = inspection.IsReadable, overrides = CreateGameDataOverrideListProjection(inspection, invocation.Options) },
				() => FormatGameDataOverrideList(inspection, invocation.Options.OnlyCompetition));
			return inspection.IsReadable ? 0 : 2;
		}
		if (command.Length == 5 && command[0] == "gamedata" && command[1] == "override" && command[2] == "show")
		{
			EnsureGameDataReadOnlyOptions(invocation.Options, "gamedata override show");
			var key = CliGameDataInspection.ParseAssetKeyPair(invocation.Command[3], invocation.Command[4]);
			var inspection = await CliGameDataInspection.InspectOverridesAsync(CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = inspection.IsReadable, overrides = CreateGameDataOverrideShowProjection(inspection, key) },
				() => FormatGameDataOverrideShow(inspection, key));
			return inspection.IsReadable ? 0 : 2;
		}
		if (Matches(command, "gamedata", "browser"))
		{
			EnsureGameDataReadOnlyOptions(invocation.Options, "gamedata browser", allowPaging: true);
			var inspection = await CliGameDataInspection.BuildBrowserAsync(CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = inspection.IsReady, browser = CreateGameDataBrowserProjection(inspection, invocation.Options) },
				() => FormatGameDataBrowser(inspection));
			return inspection.IsReady ? 0 : 2;
		}
		if (Matches(command, "gamedata", "index", "inspect"))
		{
			EnsureGameDataIndexInspectOptions(invocation.Options);
			var build = await CliGameDataIndexPlanArtifacts
				.BuildAsync(CliWorkspace.Open(invocation.Options), "rebuild")
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, inspection = CreateGameDataIndexPlanProjection(build.Document) },
				() => FormatGameDataIndexMaintenanceInspection(build.Document));
			return 0;
		}
		if (command.Length == 4 && command[0] == "gamedata" && command[1] == "index" && command[2] == "plan")
		{
			EnsureGameDataIndexPlanOptions(invocation.Options);
			var output = RequireOutput(invocation.Options, "gamedata index plan");
			var build = await CliGameDataIndexPlanArtifacts
				.BuildAsync(CliWorkspace.Open(invocation.Options), command[3])
				.ConfigureAwait(false);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(build.Document), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, output = Path.GetFullPath(output), index = CreateGameDataIndexPlanProjection(build.Document) },
				() => FormatGameDataIndexMaintenancePlan(build.Document, Path.GetFullPath(output)));
			return build.Document.IsReady ? 0 : 2;
		}
		if (Matches(command, "gamedata", "index", "validate"))
		{
			EnsureGameDataIndexValidateOptions(invocation.Options);
			var document = await CliGameDataIndexPlanArtifacts.ReadDocumentAsync(RequireGameDataIndexPlan(invocation.Options)).ConfigureAwait(false);
			var validation = await CliGameDataIndexPlanArtifacts.ValidateAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = validation.IsValid, validation = CreateGameDataIndexValidationProjection(validation) },
				() => FormatGameDataIndexMaintenanceValidation(validation));
			return validation.IsValid ? 0 : 2;
		}
		if (Matches(command, "gamedata", "index", "apply"))
		{
			EnsureGameDataIndexApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException("GameDataIndexApplyConfirmationRequired", "gamedata index apply 会重建管理器的资产索引或 Unit 部位事实；请在人工确认后显式传入 --confirm。 ");
			var document = await CliGameDataIndexPlanArtifacts.ReadDocumentAsync(RequireGameDataIndexPlan(invocation.Options)).ConfigureAwait(false);
			var execution = await CliGameDataIndexExecutor.ApplyAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = execution.Success, execution = CreateGameDataIndexExecutionProjection(execution) },
				() => FormatGameDataIndexMaintenanceExecution(execution));
			return execution.Success ? 0 : 2;
		}
		if (command.Length >= 2 && command[0] == "gamedata" && command[1] == "extract")
		{
			return await DispatchGameDataExtractAsync(invocation, command).ConfigureAwait(false);
		}
		if (Matches(command, "library", "material-fold", "plan"))
		{
			EnsureLibraryMaterialFoldPlanOptions(invocation.Options);
			var (workspace, state) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			var projection = CliMaterialFoldPlan.Build(workspace, state);
			Emit(invocation.Options,
				new { ok = projection.CanApply, materialFold = projection },
				() => CliMaterialFoldPlan.Format(projection));
			return projection.CanApply ? 0 : 2;
		}
		if (Matches(command, "library", "material-fold", "apply"))
		{
			EnsureLibraryMaterialFoldApplyOptions(invocation.Options);
			var (workspace, state) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			await using var session = await CliWriteTargetGuard
				.AcquireSessionAsync(workspace, CliWriteTargetMode.Mutation)
				.ConfigureAwait(false);
			var result = await CliMaterialFoldApplier.ApplyAsync(workspace, state, session).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = result.Succeeded, materialFold = result },
				() => FormatMaterialFoldApply(result));
			return result.Succeeded ? 0 : 2;
		}
		if (Matches(command, "library", "family-merge", "plan"))
		{
			EnsureLibraryFamilyMergePlanOptions(invocation.Options);
			var (workspace, _) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			var plan = CliFamilyMerge.BuildPlan(workspace);
			Emit(invocation.Options,
				new { ok = true, familyMerge = plan },
				() => CliFamilyMerge.FormatPlan(plan));
			return 0;
		}
		if (Matches(command, "library", "family-merge", "apply"))
		{
			EnsureLibraryFamilyMergeApplyOptions(invocation.Options);
			var (workspace, state) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			var plan = CliFamilyMerge.BuildPlan(workspace);
			if (plan.Families.Count == 0)
			{
				Emit(invocation.Options,
					new { ok = true, familyMerge = new { mergedFamilies = 0 } },
					() => CliFamilyMerge.FormatPlan(plan));
				return 0;
			}

			await using var familySession = await CliWriteTargetGuard
				.AcquireSessionAsync(workspace, CliWriteTargetMode.Mutation)
				.ConfigureAwait(false);
			var outcome = await CliFamilyMerge
				.ApplyAsync(workspace, state, plan, stage => Console.Error.WriteLine("… " + stage), CancellationToken.None)
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = outcome.Errors.Count == 0, familyMerge = outcome },
				() => CliFamilyMerge.FormatOutcome(outcome, workspace.LibraryRoot ?? string.Empty));
			return outcome.Errors.Count == 0 ? 0 : 2;
		}
		if (Matches(command, "library", "sync", "inspect"))
		{
			EnsureLibrarySyncInspectOptions(invocation.Options);
			var build = await CliLibrarySynchronizationPlanArtifacts
				.BuildAsync(CliWorkspace.Open(invocation.Options))
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, inspection = CreateLibrarySyncPlanProjection(build.Document) },
				() => FormatLibrarySyncInspection(build.Document));
			return 0;
		}
		if (Matches(command, "library", "sync", "plan"))
		{
			EnsureLibrarySyncPlanOptions(invocation.Options);
			var output = RequireOutput(invocation.Options, "library sync plan");
			var build = await CliLibrarySynchronizationPlanArtifacts
				.BuildAsync(CliWorkspace.Open(invocation.Options))
				.ConfigureAwait(false);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(build.Document), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, output = Path.GetFullPath(output), synchronization = CreateLibrarySyncPlanProjection(build.Document) },
				() => FormatLibrarySyncPlan(build.Document, Path.GetFullPath(output)));
			return build.Document.IsReady ? 0 : 2;
		}
		if (Matches(command, "library", "sync", "validate"))
		{
			EnsureLibrarySyncValidateOptions(invocation.Options);
			var document = await CliLibrarySynchronizationPlanArtifacts.ReadDocumentAsync(RequireLibrarySyncPlan(invocation.Options)).ConfigureAwait(false);
			var validation = await CliLibrarySynchronizationPlanArtifacts
				.ValidateAsync(document, CliWorkspace.Open(invocation.Options))
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = validation.IsValid, validation = CreateLibrarySyncValidationProjection(validation) },
				() => FormatLibrarySyncValidation(validation));
			return validation.IsValid ? 0 : 2;
		}
		if (Matches(command, "library", "sync", "apply"))
		{
			EnsureLibrarySyncApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException("LibrarySyncApplyConfirmationRequired", "library sync apply 会更新 library.json；请在人工确认后显式传入 --confirm。 ");
			var document = await CliLibrarySynchronizationPlanArtifacts.ReadDocumentAsync(RequireLibrarySyncPlan(invocation.Options)).ConfigureAwait(false);
			var execution = await CliLibrarySynchronizationExecutor
				.ApplyAsync(document, CliWorkspace.Open(invocation.Options))
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = execution.Success, execution = CreateLibrarySyncExecutionProjection(execution) },
				() => FormatLibrarySyncExecution(execution));
			return execution.Success ? 0 : 2;
		}
		if (command.Length == 4 && command[0] == "mod" && command[1] == "export" && command[2] == "plan")
		{
			EnsureModExportPlanOptions(invocation.Options);
			var output = RequireOutput(invocation.Options, "mod export plan");
			var build = await CliModExportPlanArtifacts
				.BuildAsync(CliWorkspace.Open(invocation.Options), invocation.Command[3])
				.ConfigureAwait(false);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(build.Document), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, output = Path.GetFullPath(output), export = build.Document },
				() => FormatModExportPlan(build.Document, Path.GetFullPath(output)));
			return build.Document.IsReady ? 0 : 2;
		}
		if (Matches(command, "mod", "export", "validate"))
		{
			EnsureModExportValidateOptions(invocation.Options);
			var document = await CliModExportPlanArtifacts.ReadDocumentAsync(RequireModExportPlan(invocation.Options)).ConfigureAwait(false);
			var validation = await CliModExportPlanArtifacts
				.ValidateAsync(document, CliWorkspace.Open(invocation.Options))
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = validation.IsValid, validation = CreateModExportValidationProjection(validation) },
				() => FormatModExportValidation(validation));
			return validation.IsValid ? 0 : 2;
		}
		if (Matches(command, "mod", "export", "apply"))
		{
			EnsureModExportApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException("ModExportApplyConfirmationRequired", "mod export apply 会在指定目录写出 Mod 压缩包；请审阅计划后显式传入 --confirm。 ");
			var document = await CliModExportPlanArtifacts.ReadDocumentAsync(RequireModExportPlan(invocation.Options)).ConfigureAwait(false);
			var execution = await CliModExportExecutor
				.ApplyAsync(document, CliWorkspace.Open(invocation.Options), RequireOutput(invocation.Options, "mod export apply"), invocation.Options.Overwrite)
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = execution.Success, execution },
				() => FormatModExportExecution(execution));
			return execution.Success ? 0 : 2;
		}
		if (command.Length >= 3 && command[0] == "mod" && command[1] == "create")
		{
			EnsureLogicalModCreateOptions(invocation.Options);
			var name = string.Join(" ", invocation.Command.Skip(2)).Trim();
			if (string.IsNullOrWhiteSpace(name))
				throw new CliUserException("ModNameRequired", "mod create 必须提供逻辑 Mod 名称。 ");
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => CliLibraryMutationOperations.CreateLogicalModAsync(session, name)).ConfigureAwait(false);
			Emit(invocation.Options,
				new
				{
					ok = result.Changed,
					mod = new
					{
						id = CliProjections.FormatId(result.Node.Id),
						name = result.Node.Metadata.Name,
						kind = result.Node.Metadata.Kind.ToString().ToLowerInvariant(),
						isLogicalContainer = result.Node.Metadata.IsLogicalContainer,
						relativePath = result.Node.RelativePath,
					},
				},
				() => $"已创建逻辑 Mod：{result.Node.Metadata.Name}（{CliProjections.FormatId(result.Node.Id)}）。");
			return result.Changed ? 0 : 2;
		}
		if (Matches(command, "mod", "list"))
		{
			EnsureNoExplicitOutput(invocation.Options);
			var (workspace, state) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			var graph = OptionRelationshipGraph.Create(state.Snapshot);
			var mods = state.Snapshot.Nodes.Values
				.OrderBy(node => node.Metadata.Kind)
				.ThenBy(node => node.Metadata.Name, StringComparer.OrdinalIgnoreCase)
				.ThenBy(node => node.Id.Value)
				.Select(node => CliProjections.CreateModProjection(node, workspace, state, graph))
				.ToArray();
			Emit(invocation.Options, new { count = mods.Length, mods, issues = state.ReadIssues }, () => FormatModList(state.Snapshot));
			return 0;
		}
		if (command.Length == 3 && command[0] == "mod" && command[1] == "show")
		{
			EnsureNoExplicitOutput(invocation.Options);
			var (workspace, state) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			var node = CliProjections.ResolveMod(state.Snapshot.Nodes, invocation.Command[2]);
			var graph = OptionRelationshipGraph.Create(state.Snapshot);
			Emit(invocation.Options, new { mod = CliProjections.CreateModProjection(node, workspace, state, graph), issues = state.ReadIssues }, () => FormatMod(node, state.Snapshot));
			return 0;
		}
		if (command.Length == 3 && command[0] == "mod" && command[1] == "analyze")
		{
			EnsureModAnalyzeOptions(invocation.Options);
			var analysis = await CliModAnalysis.BuildAsync(CliWorkspace.Open(invocation.Options), invocation.Command[2]).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = analysis.IsReady, analysis },
				() => FormatModAnalysis(analysis));
			return analysis.IsReady ? 0 : 2;
		}
		if (command.Length == 4 && command[0] == "mod" && command[1] == "external" && command[2] == "inspect")
		{
			EnsureModExternalInspectOptions(invocation.Options);
			var inspection = await CliModExternalInspection.BuildAsync(CliWorkspace.Open(invocation.Options), invocation.Command[3]).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = inspection.IsReady, external = inspection },
				() => FormatModExternalInspection(inspection));
			return inspection.IsReady ? 0 : 2;
		}
		if (command.Length == 4 && command[0] == "mod" && command[1] == "image" && command[2] == "show")
		{
			EnsureModImageShowOptions(invocation.Options);
			var (workspace, state) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			var inspection = CliModImageOperations.Inspect(state, workspace, invocation.Command[3]);
			Emit(invocation.Options,
				new { image = CreateModImageInspectionProjection(inspection), issues = state.ReadIssues },
				() => FormatModImageInspection(inspection));
			return 0;
		}
		if (command.Length == 5 && command[0] == "mod" && command[1] == "image" && command[2] == "set")
		{
			EnsureMetadataMutationOptions(invocation.Options, "mod image set");
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => CliModImageOperations.SetAsync(session, invocation.Command[3], invocation.Command[4])).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, image = CreateModImageMutationProjection(result) },
				() => FormatModImageMutation(result));
			return 0;
		}
		if (command.Length == 4 && command[0] == "mod" && command[1] == "image" && command[2] == "clear")
		{
			EnsureMetadataMutationOptions(invocation.Options, "mod image clear");
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => CliModImageOperations.ClearAsync(session, invocation.Command[3])).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, image = CreateModImageMutationProjection(result) },
				() => FormatModImageMutation(result));
			return 0;
		}
		if (command.Length == 4 && command[0] == "mod" && command[1] == "rename")
		{
			EnsureMetadataMutationOptions(invocation.Options, "mod rename");
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => CliLibraryMutationOperations.RenameAsync(session, invocation.Command[2], invocation.Command[3])).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, mutation = CreateNodeMetadataMutationProjection(result) },
				() => result.Changed
					? $"已重命名 Mod：{result.Before.Metadata.Name} → {result.After.Metadata.Name}。未自动部署。"
					: "Mod 名称未变化。未自动部署。");
			return 0;
		}
		if (command.Length == 5 && command[0] == "mod" && command[1] == "notes" && command[2] == "set")
		{
			EnsureMetadataMutationOptions(invocation.Options, "mod notes set");
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => CliLibraryMutationOperations.SetNotesAsync(session, invocation.Command[3], invocation.Command[4])).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, mutation = CreateNodeMetadataMutationProjection(result) },
				() => result.Changed ? "已更新 Mod 备注。未自动部署。" : "Mod 备注未变化。未自动部署。");
			return 0;
		}
		if (command.Length == 4 && command[0] == "mod" && command[1] == "clone")
		{
			EnsureModCloneOptions(invocation.Options);
			var (cloneWorkspace, cloneState) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			await using var cloneSession = await CliWriteTargetGuard
				.AcquireSessionAsync(cloneWorkspace, CliWriteTargetMode.Mutation)
				.ConfigureAwait(false);
			var clone = await CliModClone.RunAsync(
				cloneWorkspace,
				cloneState,
				invocation.Command[2],
				invocation.Command[3],
				stage => Console.Error.WriteLine("#progress " + stage)).ConfigureAwait(false);
			if (clone.Ok && clone.CloneName is not null)
			{
				// 副本已经在库里了（文件夹 + 自己的 id 都写好了），把它纳进快照即可。
				var synchronizer = new ModLibrarySynchronizer(new PatchFileNameParser());
				var inspection = await synchronizer
					.InspectAsync(cloneState.Snapshot, cloneWorkspace.LibraryRoot!)
					.ConfigureAwait(false);
				var applied = synchronizer.ApplyInspection(cloneState.Snapshot, inspection);
				await cloneSession.SaveSnapshotAsync(applied.Snapshot).ConfigureAwait(false);
			}
			Emit(invocation.Options, new { ok = clone.Ok, clone }, () => FormatModClone(clone));
			return clone.Ok ? 0 : 2;
		}
		if (command.Length == 3 && command[0] == "mod" && command[1] == "rebuild")
		{
			EnsureModRebuildOptions(invocation.Options);
			var (workspace, state) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			var node = ResolveModOrExplain(workspace, state, invocation.Command[2]);
			var outcome = await CliModRebuild.RunAsync(
				workspace,
				node,
				invocation.Options.HeadScale,
				stage => Console.Error.WriteLine("#progress " + stage)).ConfigureAwait(false);
			Emit(invocation.Options, new { ok = outcome.Ok, rebuild = outcome }, () => FormatModRebuild(outcome));
			return outcome.Ok ? 0 : 2;
		}
		if (command.Length == 5 && command[0] == "mod" && command[1] == "material" && command[2] == "order")
		{
			EnsureMaterialSetOptions(invocation.Options, "mod material order");
			var (orderWorkspace, orderState) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			var ordered = CliMaterialSelection.SetOrder(orderWorkspace, orderState, invocation.Command[3], invocation.Command[4]);
			Emit(invocation.Options,
				new { ok = ordered.Succeeded, material = ordered },
				() => ordered.Succeeded
					? "顺序已更新（写在结构文件里，patch 文件未改动）：\n  " + string.Join("\n  ", ordered.Notes)
					: $"排序失败：{ordered.Error}");
			return ordered.Succeeded ? 0 : 2;
		}
		if (command.Length == 5 && command[0] == "mod" && command[1] == "material" && command[2] == "set")
		{
			EnsureMaterialSetOptions(invocation.Options, "mod material set");
			var (workspace, state) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			var result = CliMaterialSelection.Set(workspace, state, invocation.Command[3], invocation.Command[4]);
			Emit(invocation.Options,
				new { ok = result.Succeeded, material = result },
				() => FormatMaterialSelection(result));
			return result.Succeeded ? 0 : 2;
		}
		if (command.Length == 4 && command[0] == "mod" && command[1] == "notes" && command[2] == "clear")
		{
			EnsureMetadataMutationOptions(invocation.Options, "mod notes clear");
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => CliLibraryMutationOperations.SetNotesAsync(session, invocation.Command[3], null)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, mutation = CreateNodeMetadataMutationProjection(result) },
				() => result.Changed ? "已清空 Mod 备注。未自动部署。" : "Mod 备注本来就是空的。未自动部署。");
			return 0;
		}
		if (command.Length >= 4 && command[0] == "mod" && command[1] == "delete" && command[2] == "plan")
		{
			EnsureModDeletionPlanOptions(invocation.Options);
			var output = RequireOutput(invocation.Options, "mod delete plan");
			var build = await CliModDeletionPlanArtifacts
				.BuildAsync(
					CliWorkspace.Open(invocation.Options),
					invocation.Command.Skip(3).ToArray(),
					invocation.Options.WithUnsharedOptions ? SafeModDeletionScope.WithUnsharedOptions : SafeModDeletionScope.Selected)
				.ConfigureAwait(false);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(build.Document), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, output = Path.GetFullPath(output), deletion = CreateModDeletionPlanDocumentProjection(build.Document) },
				() => FormatModDeletionPlanDocument(build.Document, Path.GetFullPath(output)));
			return build.Document.IsReady ? 0 : 2;
		}
		if (Matches(command, "mod", "delete", "validate"))
		{
			EnsureModDeletionValidateOptions(invocation.Options);
			var document = await CliModDeletionPlanArtifacts.ReadDocumentAsync(RequireModDeletionPlan(invocation.Options)).ConfigureAwait(false);
			var validation = await CliModDeletionPlanArtifacts.ValidateAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = validation.IsValid, validation = CreateModDeletionValidationProjection(validation) },
				() => FormatModDeletionValidation(validation));
			return validation.IsValid ? 0 : 2;
		}
		if (Matches(command, "mod", "delete", "apply"))
		{
			EnsureModDeletionApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException("ModDeletionApplyConfirmationRequired", "mod delete apply 会删除库内文件与状态；请在人工确认后显式传入 --confirm。 ");
			var document = await CliModDeletionPlanArtifacts.ReadDocumentAsync(RequireModDeletionPlan(invocation.Options)).ConfigureAwait(false);
			var execution = await CliModDeletionExecutor.ApplyAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = execution.Success, execution = CreateModDeletionApplyProjection(execution) },
				() => FormatModDeletionApply(execution));
			return execution.Success ? 0 : 2;
		}
		if (command.Length >= 4 && command[0] == "mod" && command[1] == "delete" && command[2] == "preview")
		{
			EnsureDeletionPreviewOptions(invocation.Options);
			var (workspace, state) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			var plan = CliLibraryMutationOperations.CreateDeletionPlan(
				state,
				invocation.Command.Skip(3).ToArray(),
				invocation.Options.WithUnsharedOptions ? SafeModDeletionScope.WithUnsharedOptions : SafeModDeletionScope.Selected);
			Emit(invocation.Options,
				new { ok = !plan.IsBlocked, deletion = CreateDeletionPlanProjection(plan) },
				() => FormatDeletionPlan(plan));
			return plan.IsBlocked ? 2 : 0;
		}
		if (command.Length >= 3 && command[0] == "mod" && command[1] == "delete")
		{
			EnsureDeletionMutationOptions(invocation.Options);
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => CliLibraryMutationOperations.DeleteAsync(
					session,
					invocation.Command.Skip(2).ToArray(),
					invocation.Options.WithUnsharedOptions ? SafeModDeletionScope.WithUnsharedOptions : SafeModDeletionScope.Selected)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = result.Status == CliModDeletionStatus.Completed, deletion = CreateDeletionExecutionProjection(result) },
				() => FormatDeletionExecution(result));
			return result.Status == CliModDeletionStatus.Completed ? 0 : 2;
		}
		if (command.Length >= 3 && command[0] == "mod" && command[1] == "convert-to-option")
		{
			EnsureRelationshipMutationOptions(invocation.Options, "mod convert-to-option");
			var host = RequireHost(invocation.Options);
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => CliLibraryMutationOperations.AddOptionParentsAsync(
					session,
					host,
					invocation.Command.Skip(2).ToArray())).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = result.Changed, mutation = CreateModRelationshipMutationProjection(result) },
				() => FormatModRelationshipMutation(result, adding: true));
			return result.Changed ? 0 : 2;
		}
		if (command.Length == 3 && command[0] == "option" && command[1] == "show")
		{
			EnsureOptionShowOptions(invocation.Options);
			var (_, state) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			var option = CliProjections.ResolveMod(state.Snapshot.Nodes, invocation.Command[2]);
			var scope = CliLibraryMutationOperations.InspectOptionAllHosts(state, invocation.Command[2]);
			Emit(invocation.Options,
				new { option = CreateOptionAllHostsInspectionProjection(option, scope), issues = state.ReadIssues },
				() => FormatOptionAllHostsInspection(option, scope));
			return scope.CanMutate ? 0 : 2;
		}
		if (command.Length == 3 && command[0] == "option" && command[1] is "enable-all" or "disable-all")
		{
			EnsureOptionAllHostsMutationOptions(invocation.Options, $"option {command[1]}");
			var enabled = command[1] == "enable-all";
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => CliLibraryMutationOperations.SetOptionEnabledForAllHostsAsync(session, invocation.Command[2], enabled)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, mutation = CreateOptionAllHostsMutationProjection(result) },
				() => FormatOptionAllHostsMutation(result));
			return 0;
		}
		if (command.Length == 3 && command[0] == "option" && command[1] is "enable" or "disable")
		{
			EnsureOptionMutationOptions(invocation.Options, $"option {command[1]}", requirePosition: false);
			var enabled = command[1] == "enable";
			var host = RequireHost(invocation.Options);
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => CliLibraryMutationOperations.SetOptionEnabledAsync(session, invocation.Command[2], host, enabled)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, mutation = CreateOptionRelationshipMutationProjection(result) },
				() => $"已{(enabled ? "启用" : "禁用")}当前主体下的选项。未自动部署。");
			return 0;
		}
		if (command.Length >= 3 && command[0] == "option" && command[1] is "move" or "insert")
		{
			EnsureOptionMutationOptions(invocation.Options, $"option {command[1]}", requirePosition: true);
			var host = RequireHost(invocation.Options);
			var position = invocation.Options.Position!.Value;
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => CliLibraryMutationOperations.MoveOptionsAsync(session, invocation.Command.Skip(2).ToArray(), host, position)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, mutation = CreateOptionRelationshipMutationProjection(result) },
				() => $"已重排当前主体的直属选项。自动补齐选项状态：{result.InitializedStateCount}。未自动部署。");
			return 0;
		}
		if (command.Length >= 4 && command[0] == "option" && command[1] == "parent" && command[2] is "add" or "remove")
		{
			var adding = command[2] == "add";
			EnsureRelationshipMutationOptions(invocation.Options, $"option parent {command[2]}");
			var host = RequireHost(invocation.Options);
			var optionSelectors = invocation.Command.Skip(3).ToArray();
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => adding
					? CliLibraryMutationOperations.AddOptionParentsAsync(session, host, optionSelectors)
					: CliLibraryMutationOperations.RemoveOptionParentsAsync(session, host, optionSelectors)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = result.Changed, mutation = CreateModRelationshipMutationProjection(result) },
				() => FormatModRelationshipMutation(result, adding));
			return result.Changed ? 0 : 2;
		}
		if (command.Length == 4 && command[0] == "profile" && command[1] == "align" && command[2] == "export")
		{
			EnsureProfileAlignExportOptions(invocation.Options);
			var output = RequireOutput(invocation.Options, "profile align export");
			var specification = await CliProfileAlignPlanArtifacts
				.ExportSpecAsync(CliWorkspace.Open(invocation.Options), invocation.Command[3])
				.ConfigureAwait(false);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(specification), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, output = Path.GetFullPath(output), specification },
				() => FormatProfileAlignSpecification(specification, Path.GetFullPath(output)));
			return 0;
		}
		if (command.Length == 4 && command[0] == "profile" && command[1] == "align" && command[2] == "inspect")
		{
			EnsureProfileAlignInspectOptions(invocation.Options);
			var specification = await CliProfileAlignPlanArtifacts.ReadSpecAsync(invocation.Command[3]).ConfigureAwait(false);
			var build = await CliProfileAlignPlanArtifacts
				.BuildAsync(CliWorkspace.Open(invocation.Options), specification)
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, inspection = build.Document },
				() => FormatProfileAlignInspection(build.Document));
			return build.Document.IsReady ? 0 : 2;
		}
		if (command.Length == 4 && command[0] == "profile" && command[1] == "align" && command[2] == "plan")
		{
			EnsureProfileAlignPlanOptions(invocation.Options);
			var output = RequireOutput(invocation.Options, "profile align plan");
			var specification = await CliProfileAlignPlanArtifacts.ReadSpecAsync(invocation.Command[3]).ConfigureAwait(false);
			var build = await CliProfileAlignPlanArtifacts
				.BuildAsync(CliWorkspace.Open(invocation.Options), specification)
				.ConfigureAwait(false);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(build.Document), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, output = Path.GetFullPath(output), alignment = build.Document },
				() => FormatProfileAlignPlan(build.Document, Path.GetFullPath(output)));
			return build.Document.IsReady ? 0 : 2;
		}
		if (Matches(command, "profile", "align", "validate"))
		{
			EnsureProfileAlignValidateOptions(invocation.Options);
			var document = await CliProfileAlignPlanArtifacts.ReadDocumentAsync(RequireProfileAlignPlan(invocation.Options)).ConfigureAwait(false);
			var validation = await CliProfileAlignPlanArtifacts
				.ValidateAsync(document, CliWorkspace.Open(invocation.Options))
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = validation.IsValid, validation = new { status = validation.Status.ToString().ToLowerInvariant(), document = validation.Document, diagnostics = validation.Diagnostics } },
				() => FormatProfileAlignValidation(validation));
			return validation.IsValid ? 0 : 2;
		}
		if (Matches(command, "profile", "align", "apply"))
		{
			EnsureProfileAlignApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException("ProfileAlignApplyConfirmationRequired", "profile align apply 会仅更新 profiles.json；请在审阅计划后显式传入 --confirm。 ");
			var document = await CliProfileAlignPlanArtifacts.ReadDocumentAsync(RequireProfileAlignPlan(invocation.Options)).ConfigureAwait(false);
			var execution = await CliProfileAlignExecutor.ApplyAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = execution.Success, execution },
				() => FormatProfileAlignExecution(execution));
			return execution.Success ? 0 : 2;
		}
		if (command.Length == 3 && command[0] == "profile" && command[1] == "create")
		{
			EnsureProfileMutationOptions(invocation.Options, "profile create", allowSetActive: true);
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => CliLibraryMutationOperations.CreateProfileAsync(session, invocation.Command[2], invocation.Options.SetActive)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, mutation = CreateProfileMutationProjection(result) },
				() => result.Mutation.Changed ? "已创建配置文件。未自动部署。" : "配置文件未变化。未自动部署。");
			return 0;
		}
		if (command.Length == 3 && command[0] == "profile" && command[1] == "delete")
		{
			EnsureProfileMutationOptions(invocation.Options, "profile delete");
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => CliLibraryMutationOperations.DeleteProfileAsync(session, invocation.Command[2])).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, mutation = CreateProfileMutationProjection(result) },
				() => "已删除配置文件。未自动部署；如它此前处于部署状态，请显式执行后续部署操作。");
			return 0;
		}
		if (command.Length == 4 && command[0] == "profile" && command[1] == "rename")
		{
			EnsureProfileMutationOptions(invocation.Options, "profile rename");
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => CliLibraryMutationOperations.RenameProfileAsync(session, invocation.Command[2], invocation.Command[3])).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, mutation = CreateProfileMutationProjection(result) },
				() => result.Mutation.Changed ? "已重命名配置文件。未自动部署。" : "配置文件名称未变化。未自动部署。");
			return 0;
		}
		if (command.Length == 3 && command[0] == "profile" && command[1] == "set-active")
		{
			EnsureProfileMutationOptions(invocation.Options, "profile set-active");
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => CliLibraryMutationOperations.SetActiveProfileAsync(session, invocation.Command[2])).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, mutation = CreateProfileMutationProjection(result) },
				() => result.Mutation.Changed ? "已设为活动配置。未自动部署。" : "该配置本来就是活动配置。未自动部署。");
			return 0;
		}
		if (Matches(command, "profile", "clear-active"))
		{
			EnsureProfileMutationOptions(invocation.Options, "profile clear-active");
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => CliLibraryMutationOperations.ClearActiveProfileAsync(session)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, mutation = CreateProfileMutationProjection(result) },
				() => result.Mutation.Changed ? "已清除活动配置。未自动部署。" : "当前本来没有活动配置。未自动部署。");
			return 0;
		}
		if (command.Length >= 4 && command[0] == "profile" && command[1] is "add" or "remove" or "insert" or "move" or "reorder")
		{
			var operation = command[1];
			var requiresPosition = operation is "insert" or "move";
			EnsureProfileMutationOptions(invocation.Options, $"profile {operation}", allowPosition: requiresPosition);
			if (requiresPosition && invocation.Options.Position is null)
				throw new CliUserException("ProfilePositionRequired", $"profile {operation} 必须提供 --position <从 1 开始的插入槽位>。末尾位置为当前逻辑条目数 + 1。");
			if (!requiresPosition && invocation.Options.Position is not null)
				throw new CliUserException("CommandOptionNotSupported", $"profile {operation} 不接受 --position。");

			var profileSelector = invocation.Command[2];
			var nodeSelectors = invocation.Command.Skip(3).ToArray();
			var result = await ExecuteMutationAsync(
				invocation.Options,
				session => operation switch
				{
					"add" => CliLibraryMutationOperations.AddProfileEntriesAsync(session, profileSelector, nodeSelectors),
					"remove" => CliLibraryMutationOperations.RemoveProfileEntriesAsync(session, profileSelector, nodeSelectors),
					"insert" => CliLibraryMutationOperations.InsertProfileEntriesAsync(session, profileSelector, nodeSelectors, invocation.Options.Position!.Value),
					"move" => CliLibraryMutationOperations.MoveProfileEntriesAsync(session, profileSelector, nodeSelectors, invocation.Options.Position!.Value),
					"reorder" => CliLibraryMutationOperations.ReorderProfileEntriesAsync(session, profileSelector, nodeSelectors),
					_ => throw new InvalidOperationException($"Unexpected profile operation: {operation}"),
				}).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, mutation = CreateProfileMutationProjection(result) },
				() => result.Mutation.Changed ? "已更新配置文件逻辑顺序。未自动部署。" : "配置文件条目未变化。未自动部署。");
			return 0;
		}
		if (Matches(command, "profile", "list"))
		{
			EnsureNoExplicitOutput(invocation.Options);
			var (workspace, state) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			var profiles = state.Snapshot.Profiles
				.OrderBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase)
				.ThenBy(profile => profile.Id.Value)
				.Select(profile => CliProjections.CreateProfileProjection(profile, workspace, state))
				.ToArray();
			Emit(invocation.Options, new { count = profiles.Length, profiles, issues = state.ReadIssues }, () => FormatProfileList(state.Snapshot));
			return 0;
		}
		if (Matches(command, "deploy", "deactivate", "plan"))
		{
			EnsureDeactivationPlanOptions(invocation.Options);
			var output = RequireOutput(invocation.Options, "deploy deactivate plan");
			var build = await CliDeactivationPlanArtifacts.BuildAsync(CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(build.Document), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, output = Path.GetFullPath(output), deactivation = CreateDeactivationPlanProjection(build.Document) },
				() => FormatDeactivationPlan(build.Document, Path.GetFullPath(output)));
			return build.Document.IsReady ? 0 : 2;
		}
		if (Matches(command, "deploy", "deactivate", "validate"))
		{
			EnsureDeactivationValidateOptions(invocation.Options);
			var document = await CliDeactivationPlanArtifacts.ReadDocumentAsync(RequireDeactivationPlan(invocation.Options)).ConfigureAwait(false);
			var validation = await CliDeactivationPlanArtifacts.ValidateAsync(document, CliWorkspace.Open(invocation.Options), includeProcessCheck: true).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = validation.IsValid, validation = CreateDeactivationValidationProjection(validation) },
				() => FormatDeactivationValidation(validation));
			return validation.IsValid ? 0 : 2;
		}
		if (Matches(command, "deploy", "deactivate", "apply"))
		{
			EnsureDeactivationApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException("DeactivationApplyConfirmationRequired", "deploy deactivate apply 会删除已证明归属的 GameData Patch；请显式传入 --confirm。 ");
			var document = await CliDeactivationPlanArtifacts.ReadDocumentAsync(RequireDeactivationPlan(invocation.Options)).ConfigureAwait(false);
			var execution = await CliDeactivationExecutor.ApplyAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = execution.Success, execution = CreateDeploymentExecutionProjection(execution) },
				() => FormatDeploymentExecution(execution));
			return execution.Success ? 0 : 2;
		}
		if (command.Length is 2 or 3 && command[0] == "deploy" && command[1] == "plan")
		{
			EnsureDeploymentPlanOptions(invocation.Options);
			var output = RequireOutput(invocation.Options, "deploy plan");
			var workspace = CliWorkspace.Open(invocation.Options);
			var selector = invocation.Command.Count == 3 ? invocation.Command[2] : null;
			var build = await CliDeploymentPlanArtifacts.BuildAsync(workspace, selector).ConfigureAwait(false);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(build.Document), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, output = Path.GetFullPath(output), deployment = CreateDeploymentPlanProjection(build.Document) },
				() => FormatDeploymentPlan(build.Document, Path.GetFullPath(output)));
			return build.Document.IsReady ? 0 : 2;
		}
		if (Matches(command, "deploy", "validate"))
		{
			EnsureDeploymentValidateOptions(invocation.Options);
			var document = await CliDeploymentPlanArtifacts.ReadDocumentAsync(RequireDeploymentPlan(invocation.Options)).ConfigureAwait(false);
			var validation = await CliDeploymentPlanArtifacts.ValidateAsync(document, CliWorkspace.Open(invocation.Options), includeProcessCheck: true).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = validation.IsValid, validation = CreateDeploymentValidationProjection(validation) },
				() => FormatDeploymentValidation(validation));
			return validation.IsValid ? 0 : 2;
		}
		if (Matches(command, "deploy", "apply"))
		{
			EnsureDeploymentApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException("DeploymentApplyConfirmationRequired", "deploy apply 会写入 GameData；请在人工确认后显式传入 --confirm。 ");
			var document = await CliDeploymentPlanArtifacts.ReadDocumentAsync(RequireDeploymentPlan(invocation.Options)).ConfigureAwait(false);
			var execution = await CliDeploymentExecutor.ApplyAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = execution.Success, execution = CreateDeploymentExecutionProjection(execution) },
				() => FormatDeploymentExecution(execution));
			return execution.Success ? 0 : 2;
		}
		if (command.Length >= 4 && command[0] == "patch" && command[1] == "repackage" && command[2] == "inspect")
		{
			EnsurePatchRepackagingInspectOptions(invocation.Options);
			var build = await CliPatchResourceRepackagingPlanArtifacts
				.BuildAsync(CliWorkspace.Open(invocation.Options), invocation.Command.Skip(3).ToArray())
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, inspection = CreatePatchResourceRepackagingPlanProjection(build.Document) },
				() => FormatPatchResourceRepackagingInspection(build.Document));
			return 0;
		}
		if (command.Length >= 4 && command[0] == "patch" && command[1] == "repackage" && command[2] == "plan")
		{
			EnsurePatchRepackagingPlanOptions(invocation.Options);
			var output = RequireOutput(invocation.Options, "patch repackage plan");
			var build = await CliPatchResourceRepackagingPlanArtifacts
				.BuildAsync(CliWorkspace.Open(invocation.Options), invocation.Command.Skip(3).ToArray())
				.ConfigureAwait(false);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(build.Document), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, output = Path.GetFullPath(output), repackage = CreatePatchResourceRepackagingPlanProjection(build.Document) },
				() => FormatPatchResourceRepackagingPlan(build.Document, Path.GetFullPath(output)));
			return build.Document.IsReady ? 0 : 2;
		}
		if (Matches(command, "patch", "repackage", "validate"))
		{
			EnsurePatchRepackagingValidateOptions(invocation.Options);
			var document = await CliPatchResourceRepackagingPlanArtifacts.ReadDocumentAsync(RequirePatchResourcePlan(invocation.Options)).ConfigureAwait(false);
			var validation = await CliPatchResourceRepackagingPlanArtifacts.ValidateAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = validation.IsValid, validation = CreatePatchResourceRepackagingValidationProjection(validation) },
				() => FormatPatchResourceRepackagingValidation(validation));
			return validation.IsValid ? 0 : 2;
		}
		if (Matches(command, "patch", "repackage", "apply"))
		{
			EnsurePatchRepackagingApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException("PatchResourceApplyConfirmationRequired", "patch repackage apply 会写出一个新的独立 Patch 目录；请在人工确认后显式传入 --confirm。 ");
			var document = await CliPatchResourceRepackagingPlanArtifacts.ReadDocumentAsync(RequirePatchResourcePlan(invocation.Options)).ConfigureAwait(false);
			var execution = await CliPatchResourceRepackagingExecutor.ApplyAsync(document, CliWorkspace.Open(invocation.Options), RequireOutput(invocation.Options, "patch repackage apply")).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = execution.Success, execution = CreatePatchResourceRepackagingExecutionProjection(execution) },
				() => FormatPatchResourceRepackagingExecution(execution));
			return execution.Success ? 0 : 2;
		}
		if (command.Length >= 3 && command[0] == "patch" && command[1] == "entries" && command[2] == "list")
		{
			EnsurePatchPrimitiveReadOptions(invocation.Options, "patch entries list");
			if (command.Length != 4)
				throw new CliUserException("InvalidArguments", "patch entries list <patch.toc 路径> [--json]");
			var summary = await CliPatchPrimitives.DescribeAsync(invocation.Command[3], withEntries: true).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, patch = summary },
				() => FormatPatchEntries(summary));
			return 0;
		}
		if (command.Length >= 3 && command[0] == "patch" && command[1] == "entry" && command[2] == "show")
		{
			EnsurePatchPrimitiveReadOptions(invocation.Options, "patch entry show");
			if (command.Length != 6)
				throw new CliUserException("InvalidArguments", "patch entry show <patch.toc 路径> <0xtypeid> <0xfileid> [--json]");
			var key = CliPatchPrimitives.ParseAssetKey(invocation.Command[4], invocation.Command[5]);
			var entry = await CliPatchPrimitives.RequireEntryAsync(invocation.Command[3], key).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, entry = ProjectPatchEntry(entry) },
				() => $"0x{key.TypeId:x16}/0x{key.FileId:x16}  {CliPatchPrimitives.DescribeKind(key.TypeId)}  toc={entry.TocDataSize} stream={entry.StreamSize} gpu={entry.GpuResourceSize}");
			return 0;
		}
		if (command.Length >= 3 && command[0] == "patch" && command[1] == "entry" && command[2] == "export")
		{
			EnsurePatchPrimitiveExportOptions(invocation.Options, "patch entry export");
			if (command.Length != 6)
				throw new CliUserException("InvalidArguments", "patch entry export <patch.toc 路径> <0xtypeid> <0xfileid> --output <目录> [--overwrite] [--json]");
			var key = CliPatchPrimitives.ParseAssetKey(invocation.Command[4], invocation.Command[5]);
			var exported = await CliPatchPrimitives.ExportEntryAsync(
				invocation.Command[3], key,
				RequireOutput(invocation.Options, "patch entry export"),
				invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, export = exported },
				() => $"已导出 0x{key.TypeId:x16}/0x{key.FileId:x16} 的三段裸载荷到：{exported.KeyDirectory}");
			return 0;
		}
		if (command.Length >= 2 && command[0] == "patch" && command[1] == "compose")
		{
			EnsurePatchPrimitiveExportOptions(invocation.Options, "patch compose");
			if (string.IsNullOrWhiteSpace(invocation.Options.Header))
				throw new CliUserException("PatchComposeHeaderRequired", "patch compose 需要 --header <patch.toc> 指定头部模板（决定 TOC 头与类型表）。");
			var selections = ResolveComposeSelections(invocation.Options.Picks, "patch compose");
			var composed = await CliPatchPrimitives.ComposeAsync(
				invocation.Options.Header,
				selections,
				RequireOutput(invocation.Options, "patch compose"),
				invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = composed.Success, compose = composed },
				() => $"已合并 {composed.AffectedEntryCount} 个条目到新 Patch：{composed.OutputDirectory}");
			return composed.Success ? 0 : 2;
		}
		if (command.Length >= 2 && command[0] == "patch" && command[1] == "edit")
		{
			EnsurePatchPrimitiveExportOptions(invocation.Options, "patch edit");
			var source = invocation.Command.Count >= 3
				? invocation.Command[2]
				: throw new CliUserException("InvalidArguments", "patch edit <源 patch.toc> (--keys <要隐藏的 unit> | --remove-key <key> | --add-key <key>) --output <目录> [--overwrite] [--json]");
			var hideKeys = string.IsNullOrWhiteSpace(invocation.Options.Keys)
				? Array.Empty<AdaptationAssetKey>()
				: CliPatchPrimitives.ResolveKeys(invocation.Options.Keys, "patch edit --keys");
			var removeKeys = string.IsNullOrWhiteSpace(invocation.Options.RemoveKeys)
				? Array.Empty<AdaptationAssetKey>()
				: CliPatchPrimitives.ResolveKeys(invocation.Options.RemoveKeys, "patch edit --remove-key");
			var addKeys = string.IsNullOrWhiteSpace(invocation.Options.AddKeys)
				? Array.Empty<AdaptationAssetKey>()
				: CliPatchPrimitives.ResolveKeys(invocation.Options.AddKeys, "patch edit --add-key");
			var edited = await CliPatchPrimitives.EditAsync(
				source, addKeys, removeKeys, hideKeys,
				RequireOutput(invocation.Options, "patch edit"),
				invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = edited.Success, edit = edited },
				() => $"已对 {edited.AffectedEntryCount} 个条目执行条目级修改，输出：{edited.OutputDirectory}");
			return edited.Success ? 0 : 2;
		}
		if (command.Length >= 2 && command[0] == "patch" && command[1] == "hide-unit")
		{
			EnsurePatchPrimitiveExportOptions(invocation.Options, "patch hide-unit");
			var source = invocation.Command.Count >= 3
				? invocation.Command[2]
				: throw new CliUserException("InvalidArguments", "patch hide-unit <源 patch.toc> --keys <要隐藏的 unit 列表> --output <目录> [--overwrite] [--json]");
			var keys = CliPatchPrimitives.ResolveKeys(invocation.Options.Keys, "patch hide-unit --keys");
			var hidden = await CliPatchPrimitives.HideUnitsAsync(
				source, keys,
				RequireOutput(invocation.Options, "patch hide-unit"),
				invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = hidden.Success, hideUnit = hidden },
				() => $"已生成 {hidden.AffectedEntryCount} 个隐藏 Unit 的新 Patch：{hidden.OutputDirectory}");
			return hidden.Success ? 0 : 2;
		}
		if (command.Length >= 2 && command[0] == "patch" && command[1] == "primitive")
		{
			EnsurePatchPrimitiveExportOptions(invocation.Options, "patch primitive");
			if (command.Length < 5)
				throw new CliUserException(
					"InvalidArguments",
					"patch primitive <源 patch.toc> <形状> <尺寸> [xy|yz] [x,y,z] [static] --keys <unit 列表> --output <目录> [--overwrite] [--json]\n" +
					"  形状：tri | quad | cube | sphere\n" +
					"  尺寸：quad/tri 用 \"宽,高\"；cube 用 \"边长\"；sphere 用 \"半径\"（单位：米）\n" +
					"  yz   ：四边形落在 X=0 平面（宽沿 Y、高沿 Z，法线朝 +X）\n" +
					"  x,y,z：中心点（默认 0,0,0）\n" +
					"  static：不绑骨（骨骼权重全 0）");
			var primitiveSource = command[2];
			var shape = command[3].ToLowerInvariant() switch
			{
				"tri" or "triangle" => CanonicalPrimitiveShape.Triangle,
				"quad" => CanonicalPrimitiveShape.Quad,
				"cube" => CanonicalPrimitiveShape.Cube,
				"sphere" => CanonicalPrimitiveShape.Sphere,
				_ => throw new CliUserException("PatchPrimitiveShapeInvalid", $"不认识的形状：{command[3]}（tri | quad | cube | sphere）")
			};
			var sizeParts = command[4].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
			if (sizeParts.Length == 0 ||
				!float.TryParse(sizeParts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var sizeWidth) ||
				sizeWidth <= 0)
				throw new CliUserException("PatchPrimitiveSizeInvalid", $"尺寸无法解析：{command[4]}（示例：0.15,0.15 或 0.3）");
			var sizeHeight = sizeWidth;
			if (sizeParts.Length > 1 &&
				(!float.TryParse(sizeParts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out sizeHeight) || sizeHeight <= 0))
				throw new CliUserException("PatchPrimitiveSizeInvalid", $"尺寸无法解析：{command[4]}");
			var primitivePlane = CanonicalPrimitivePlane.Xy;
			var primitiveCenter = Vector3.Zero;
			var primitiveNoSkin = false;
			ulong? primitiveMaterialId = null;
			float primitiveBackdropScale = 0f;
			float primitiveBackdropOffsetY = 0f;
			for (var extra = 5; extra < command.Length; extra++)
			{
				var token = command[extra];
				if (string.Equals(token, "xy", StringComparison.OrdinalIgnoreCase) ||
					string.Equals(token, "yz", StringComparison.OrdinalIgnoreCase) ||
					string.Equals(token, "xz", StringComparison.OrdinalIgnoreCase))
				{
					primitivePlane = token.ToLowerInvariant() switch
					{
						"yz" => CanonicalPrimitivePlane.Yz,
						"xz" => CanonicalPrimitivePlane.Xz,
						_ => CanonicalPrimitivePlane.Xy
					};
					continue;
				}
				if (string.Equals(token, "static", StringComparison.OrdinalIgnoreCase))
				{
					primitiveNoSkin = true;
					continue;
				}
				if (token.StartsWith("backdy=", StringComparison.OrdinalIgnoreCase))
				{
					var rawDy = token.Substring(7);
					if (!float.TryParse(rawDy, NumberStyles.Float, CultureInfo.InvariantCulture, out var dyValue))
						throw new CliUserException("PatchPrimitiveBackdropInvalid", $"背景板横向偏移无法解析：{token}");
					primitiveBackdropOffsetY = dyValue;
					continue;
				}
				if (token.StartsWith("back=", StringComparison.OrdinalIgnoreCase))
				{
					var rawBack = token.Substring(5);
					if (!float.TryParse(rawBack, NumberStyles.Float, CultureInfo.InvariantCulture, out var backScale) || backScale <= 0)
						throw new CliUserException("PatchPrimitiveBackdropInvalid", $"背景板倍数无法解析：{token}（示例 back=1.25）");
					primitiveBackdropScale = backScale;
					continue;
				}
				if (token.StartsWith("mat=", StringComparison.OrdinalIgnoreCase))
				{
					var rawMaterial = token.Substring(4);
					var hex = rawMaterial.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? rawMaterial.Substring(2) : rawMaterial;
					if (!ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var parsedMaterial))
						throw new CliUserException("PatchPrimitiveMaterialInvalid", $"材质 id 无法解析：{token}（示例 mat=0x1234abcd5678ef90）");
					primitiveMaterialId = parsedMaterial;
					continue;
				}
				var centerParts = token.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
				if (centerParts.Length == 3 &&
					float.TryParse(centerParts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var cx) &&
					float.TryParse(centerParts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var cy) &&
					float.TryParse(centerParts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var cz))
				{
					primitiveCenter = new Vector3(cx, cy, cz);
					continue;
				}
				throw new CliUserException("PatchPrimitiveArgumentInvalid", $"无法识别的参数：{token}（可用：xy | yz | x,y,z | static）");
			}
			var primitiveSpec = new CanonicalPrimitiveSpec(
				shape, sizeWidth, sizeHeight, Depth: 0f, Center: primitiveCenter, Segments: 12,
				Plane: primitivePlane, NoSkin: primitiveNoSkin, MaterialId: primitiveMaterialId,
				BackdropScale: primitiveBackdropScale, BackdropOffsetY: primitiveBackdropOffsetY);
			var primitiveKeys = CliPatchPrimitives.ResolveKeys(invocation.Options.Keys, "patch primitive --keys");
			var placed = await CliPatchPrimitives.PlacePrimitiveAsync(
				primitiveSource, primitiveKeys, primitiveSpec,
				RequireOutput(invocation.Options, "patch primitive"),
				invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = placed.Success, primitive = placed, shape = shape.ToString(), width = sizeWidth, height = sizeHeight },
				() => $"已把 {placed.AffectedEntryCount} 个 Unit 的几何换成 {shape} {sizeWidth}x{sizeHeight}：{placed.OutputDirectory}");
			return placed.Success ? 0 : 2;
		}
		if (command.Length >= 3 && command[0] == "unit" && command[1] == "show")
		{
			EnsureUnitReadOptions(invocation.Options, "unit show");
			var keys = CliPatchPrimitives.ResolveKeys(invocation.Options.Keys, "unit show --keys");
			var units = await CliUnitInspection.ShowAsync(invocation.Command[2], keys).ConfigureAwait(false);
			Emit(invocation.Options, new { ok = true, units }, () => FormatUnitStructures(units));
			return 0;
		}
		if (command.Length >= 3 && command[0] == "unit" && command[1] == "geometry")
		{
			EnsureUnitReadOptions(invocation.Options, "unit geometry");
			var keys = CliPatchPrimitives.ResolveKeys(invocation.Options.Keys, "unit geometry --keys");
			var units = await CliUnitInspection.GeometryAsync(invocation.Command[2], keys).ConfigureAwait(false);
			Emit(invocation.Options, new { ok = true, units }, () => FormatUnitGeometry(units));
			return 0;
		}
		if (command.Length >= 3 && command[0] == "unit" && command[1] == "bones")
		{
			EnsureUnitReadOptions(invocation.Options, "unit bones");
			var keys = CliPatchPrimitives.ResolveKeys(invocation.Options.Keys, "unit bones --keys");
			var units = await CliUnitInspection.BonesAsync(invocation.Command[2], keys).ConfigureAwait(false);
			Emit(invocation.Options, new { ok = true, units }, () => FormatUnitBones(units));
			return 0;
		}
		if (command.Length >= 3 && command[0] == "gamedata" && command[1] == "equipment" && command[2] == "list")
		{
			EnsureEquipmentFactsOptions(invocation.Options, "gamedata equipment list");
			var workspace = CliWorkspace.Open(invocation.Options);
			// 装备权威表现在来自索引数据库，不再需要 --game-data。
			var snapshot = await CliEquipmentFacts.LoadAsync(
				new StoragePaths(workspace.ManagerRoot ?? Directory.GetCurrentDirectory(), workspace.LibraryRoot), default).ConfigureAwait(false);
			var filter = CliEquipmentFacts.ParseKind(invocation.Options.Kind);
			var result = CliEquipmentFacts.Project(snapshot, filter, invocation.Options.ArchiveId);
			Emit(invocation.Options,
				new
				{
					ok = true,
					equipment = new
					{
						result.SourcePath,
						result.SourceFingerprint,
						result.PreferredLocale,
						result.KitCount,
						kind = invocation.Options.Kind ?? "all",
						result.Kits,
						keys = CliEquipmentFacts.DistinctUnitKeys(result).Select(key => new { typeId = key.TypeId, fileId = key.FileId }),
					},
				},
				() => FormatEquipmentFacts(result, invocation.Options.Kind));
			return 0;
		}
		if (command.Length >= 3 && command[0] == "gamedata" && command[1] == "equipment" && command[2] == "show")
		{
			EnsureEquipmentFactsOptions(invocation.Options, "gamedata equipment show");
			var workspace = CliWorkspace.Open(invocation.Options);
			// 装备权威表现在来自索引数据库，不再需要 --game-data。
			var snapshot = await CliEquipmentFacts.LoadAsync(
				new StoragePaths(workspace.ManagerRoot ?? Directory.GetCurrentDirectory(), workspace.LibraryRoot), default).ConfigureAwait(false);
			var filter = CliEquipmentFacts.ParseKind(invocation.Options.Kind);
			var result = CliEquipmentFacts.Project(snapshot, filter, invocation.Options.ArchiveId);
			Emit(invocation.Options, new { ok = true, equipment = result }, () => FormatEquipmentFactsDetail(result));
			return 0;
		}
		if (command.Length >= 4 && command[0] == "equipment" && command[1] == "helmet-merge" && command[2] == "inspect")
		{
			EnsureHelmetMergeInspectOptions(invocation.Options);
			var build = await CliHelmetToArmorMergePlanArtifacts
				.BuildAsync(CliWorkspace.Open(invocation.Options), invocation.Command.Skip(3).ToArray())
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, inspection = CreateHelmetMergePlanProjection(build.Document) },
				() => FormatHelmetMergeInspection(build.Document));
			return 0;
		}
		if (command.Length >= 4 && command[0] == "equipment" && command[1] == "helmet-merge" && command[2] == "plan")
		{
			EnsureHelmetMergePlanOptions(invocation.Options);
			var output = RequireOutput(invocation.Options, "equipment helmet-merge plan");
			var build = await CliHelmetToArmorMergePlanArtifacts
				.BuildAsync(CliWorkspace.Open(invocation.Options), invocation.Command.Skip(3).ToArray())
				.ConfigureAwait(false);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(build.Document), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, output = Path.GetFullPath(output), helmetMerge = CreateHelmetMergePlanProjection(build.Document) },
				() => FormatHelmetMergePlan(build.Document, Path.GetFullPath(output)));
			return build.Document.IsReady ? 0 : 2;
		}
		if (Matches(command, "equipment", "helmet-merge", "validate"))
		{
			EnsureHelmetMergeValidateOptions(invocation.Options);
			var document = await CliHelmetToArmorMergePlanArtifacts.ReadDocumentAsync(RequireHelmetMergePlan(invocation.Options)).ConfigureAwait(false);
			var validation = await CliHelmetToArmorMergePlanArtifacts.ValidateAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = validation.IsValid, validation = CreateHelmetMergeValidationProjection(validation) },
				() => FormatHelmetMergeValidation(validation));
			return validation.IsValid ? 0 : 2;
		}
		if (Matches(command, "equipment", "helmet-merge", "apply"))
		{
			EnsureHelmetMergeApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException("HelmetMergeApplyConfirmationRequired", "equipment helmet-merge apply 会写出新的独立 Patch；请在人工确认后显式传入 --confirm。 ");
			var document = await CliHelmetToArmorMergePlanArtifacts.ReadDocumentAsync(RequireHelmetMergePlan(invocation.Options)).ConfigureAwait(false);
			var execution = await CliHelmetToArmorMergeExecutor.ApplyAsync(
				document,
				CliWorkspace.Open(invocation.Options),
				RequireOutput(invocation.Options, "equipment helmet-merge apply"))
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = execution.Success, execution = CreateHelmetMergeExecutionProjection(execution) },
				() => FormatHelmetMergeExecution(execution));
			return execution.Success ? 0 : 2;
		}
		if (command.Length == 4 && command[0] == "equipment" && command[1] == "armor-normalize" && command[2] == "inspect")
		{
			EnsureArmorNormalizeInspectOptions(invocation.Options);
			var build = await CliArmorNormalizationPlanArtifacts.BuildAsync(CliWorkspace.Open(invocation.Options), command[3]).ConfigureAwait(false);
			Emit(invocation.Options, new { ok = build.Document.IsReady, inspection = CreateArmorNormalizationPlanProjection(build.Document) }, () => FormatArmorNormalizationInspection(build.Document));
			return 0;
		}
		if (command.Length == 4 && command[0] == "equipment" && command[1] == "armor-normalize" && command[2] == "plan")
		{
			EnsureArmorNormalizePlanOptions(invocation.Options);
			var output = RequireOutput(invocation.Options, "equipment armor-normalize plan");
			var build = await CliArmorNormalizationPlanArtifacts.BuildAsync(CliWorkspace.Open(invocation.Options), command[3]).ConfigureAwait(false);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(build.Document), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options, new { ok = build.Document.IsReady, output = Path.GetFullPath(output), armorNormalize = CreateArmorNormalizationPlanProjection(build.Document) }, () => FormatArmorNormalizationPlan(build.Document, Path.GetFullPath(output)));
			return build.Document.IsReady ? 0 : 2;
		}
		if (Matches(command, "equipment", "armor-normalize", "validate"))
		{
			EnsureArmorNormalizeValidateOptions(invocation.Options);
			var document = await CliArmorNormalizationPlanArtifacts.ReadDocumentAsync(RequireArmorNormalizePlan(invocation.Options)).ConfigureAwait(false);
			var validation = await CliArmorNormalizationPlanArtifacts.ValidateAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options, new { ok = validation.IsValid, validation = CreateArmorNormalizationValidationProjection(validation) }, () => FormatArmorNormalizationValidation(validation));
			return validation.IsValid ? 0 : 2;
		}
		if (Matches(command, "equipment", "armor-normalize", "apply"))
		{
			EnsureArmorNormalizeApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException("ArmorNormalizeApplyConfirmationRequired", "equipment armor-normalize apply 会写出新的独立 Mod；请审阅计划后显式传入 --confirm。 ");
			var document = await CliArmorNormalizationPlanArtifacts.ReadDocumentAsync(RequireArmorNormalizePlan(invocation.Options)).ConfigureAwait(false);
			var execution = await CliArmorNormalizationExecutor.ApplyAsync(document, CliWorkspace.Open(invocation.Options), RequireOutput(invocation.Options, "equipment armor-normalize apply")).ConfigureAwait(false);
			Emit(invocation.Options, new { ok = execution.Success, execution }, () => $"{(execution.Success ? "护甲规整输出完成" : "护甲规整输出失败")}：{execution.OutputDirectory ?? "未发布"}；Patch {execution.ProcessedPatches}；重建 {execution.RebuiltUnits}；隐藏 {execution.HiddenUnits}。");
			return execution.Success ? 0 : 2;
		}
		if (command.Length >= 4 && command[0] == "equipment" && command[1] == "cross-armor" && command[2] == "inspect")
		{
			EnsureCrossArmorInspectOptions(invocation.Options);
			if (command.Length != 4)
				throw new CliUserException("CrossArmorSourceRequired", "equipment cross-armor inspect 只接受一个来源 Mod GUID 或唯一前缀。 ");
			var build = await CliCrossArmorTransferPlanArtifacts
				.BuildAsync(CliWorkspace.Open(invocation.Options), command[3])
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, inspection = CreateCrossArmorPlanProjection(build.Document) },
				() => FormatCrossArmorInspection(build.Document));
			return 0;
		}
		if (command.Length >= 4 && command[0] == "equipment" && command[1] == "cross-armor" && command[2] == "plan")
		{
			EnsureCrossArmorPlanOptions(invocation.Options);
			if (command.Length != 4)
				throw new CliUserException("CrossArmorSourceRequired", "equipment cross-armor plan 只接受一个来源 Mod GUID 或唯一前缀。 ");
			var output = RequireOutput(invocation.Options, "equipment cross-armor plan");
			var build = await CliCrossArmorTransferPlanArtifacts
				.BuildAsync(CliWorkspace.Open(invocation.Options), command[3])
				.ConfigureAwait(false);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(build.Document), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, output = Path.GetFullPath(output), crossArmor = CreateCrossArmorPlanProjection(build.Document) },
				() => FormatCrossArmorPlan(build.Document, Path.GetFullPath(output)));
			return build.Document.IsReady ? 0 : 2;
		}
		if (Matches(command, "equipment", "cross-armor", "validate"))
		{
			EnsureCrossArmorValidateOptions(invocation.Options);
			var document = await CliCrossArmorTransferPlanArtifacts.ReadDocumentAsync(RequireCrossArmorPlan(invocation.Options)).ConfigureAwait(false);
			var validation = await CliCrossArmorTransferPlanArtifacts.ValidateAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = validation.IsValid, validation = CreateCrossArmorValidationProjection(validation) },
				() => FormatCrossArmorValidation(validation));
			return validation.IsValid ? 0 : 2;
		}
		if (Matches(command, "equipment", "cross-armor", "apply"))
		{
			EnsureCrossArmorApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException("CrossArmorApplyConfirmationRequired", "equipment cross-armor apply 会写出新的独立 Patch；请在人工确认后显式传入 --confirm。 ");
			var document = await CliCrossArmorTransferPlanArtifacts.ReadDocumentAsync(RequireCrossArmorPlan(invocation.Options)).ConfigureAwait(false);
			var execution = await CliCrossArmorTransferExecutor.ApplyAsync(
				document,
				CliWorkspace.Open(invocation.Options),
				RequireOutput(invocation.Options, "equipment cross-armor apply"))
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = execution.Success, execution = CreateCrossArmorExecutionProjection(execution) },
				() => FormatCrossArmorExecution(execution));
			return execution.Success ? 0 : 2;
		}
		if (command.Length >= 4 && command[0] == "patch" && command[1] == "repair" && command[2] == "batch" && command[3] == "inspect")
		{
			EnsureBatchPatchRepairInspectOptions(invocation.Options);
			var build = await CliBatchPatchRepairPlanArtifacts
				.BuildAsync(CliWorkspace.Open(invocation.Options), invocation.Command.Skip(4).ToArray())
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, inspection = CreateBatchPatchRepairPlanProjection(build.Document) },
				() => FormatBatchPatchRepairInspection(build.Document));
			return build.Document.IsReady ? 0 : 2;
		}
		if (command.Length >= 4 && command[0] == "patch" && command[1] == "repair" && command[2] == "batch" && command[3] == "plan")
		{
			EnsureBatchPatchRepairPlanOptions(invocation.Options);
			var output = RequireOutput(invocation.Options, "patch repair batch plan");
			var build = await CliBatchPatchRepairPlanArtifacts
				.BuildAsync(CliWorkspace.Open(invocation.Options), invocation.Command.Skip(4).ToArray())
				.ConfigureAwait(false);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(build.Document), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, output = Path.GetFullPath(output), repair = CreateBatchPatchRepairPlanProjection(build.Document) },
				() => FormatBatchPatchRepairPlan(build.Document, Path.GetFullPath(output)));
			return build.Document.IsReady ? 0 : 2;
		}
		if (Matches(command, "patch", "repair", "batch", "validate"))
		{
			EnsureBatchPatchRepairValidateOptions(invocation.Options);
			var document = await CliBatchPatchRepairPlanArtifacts.ReadDocumentAsync(RequireBatchPatchRepairPlan(invocation.Options)).ConfigureAwait(false);
			var validation = await CliBatchPatchRepairPlanArtifacts.ValidateAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = validation.IsValid, validation = CreateBatchPatchRepairValidationProjection(validation) },
				() => FormatBatchPatchRepairValidation(validation));
			return validation.IsValid ? 0 : 2;
		}
		if (Matches(command, "patch", "repair", "batch", "apply"))
		{
			EnsureBatchPatchRepairApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException("BatchRepairApplyConfirmationRequired", "patch repair batch apply 会备份并原地替换计划中选中的 Mod Patch；请在审阅计划后显式传入 --confirm。 ");
			var document = await CliBatchPatchRepairPlanArtifacts.ReadDocumentAsync(RequireBatchPatchRepairPlan(invocation.Options)).ConfigureAwait(false);
			var execution = await CliBatchPatchRepairExecutor.ApplyAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = execution.Success, execution = CreateBatchPatchRepairExecutionProjection(execution) },
				() => FormatBatchPatchRepairExecution(execution));
			return execution.Success ? 0 : 2;
		}
		if (command.Length is 4 or 5 && command[0] == "patch" && command[1] == "repair" && command[2] == "inspect")
		{
			EnsureSameKeyInspectOptions(invocation.Options);
			var inspection = await CliSameKeyReconstructionPlanArtifacts
				.InspectAsync(CliWorkspace.Open(invocation.Options), invocation.Command[3], command.Length == 5 ? invocation.Command[4] : null)
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = inspection.Inspection.Summary?.CanAttemptGenerate == true && !inspection.Inspection.Diagnostics.Any(diagnostic => diagnostic.Blocking), inspection = CreateSameKeyInspectionProjection(inspection.Inspection) },
				() => FormatSameKeyInspection(inspection.Inspection));
			return 0;
		}
		if (command.Length == 5 && command[0] == "patch" && command[1] == "repair" && command[2] == "plan")
		{
			EnsureSameKeyPlanOptions(invocation.Options);
			var output = RequireOutput(invocation.Options, "patch repair plan");
			var build = await CliSameKeyReconstructionPlanArtifacts
				.BuildAsync(CliWorkspace.Open(invocation.Options), invocation.Command[3], invocation.Command[4])
				.ConfigureAwait(false);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(build.Document), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = build.Document.IsReady, output = Path.GetFullPath(output), repair = CreateSameKeyPlanProjection(build.Document) },
				() => FormatSameKeyPlan(build.Document, Path.GetFullPath(output)));
			return build.Document.IsReady ? 0 : 2;
		}
		if (Matches(command, "patch", "repair", "validate"))
		{
			EnsureSameKeyValidateOptions(invocation.Options);
			var document = await CliSameKeyReconstructionPlanArtifacts.ReadDocumentAsync(RequireSameKeyPlan(invocation.Options)).ConfigureAwait(false);
			var validation = await CliSameKeyReconstructionPlanArtifacts.ValidateAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = validation.IsValid, validation = CreateSameKeyValidationProjection(validation) },
				() => FormatSameKeyValidation(validation));
			return validation.IsValid ? 0 : 2;
		}
		if (Matches(command, "patch", "repair", "apply"))
		{
			EnsureSameKeyApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException("SameKeyApplyConfirmationRequired", "patch repair apply 会写出一个新的 Same-key 候选 Patch；请在人工确认后显式传入 --confirm。 ");
			var document = await CliSameKeyReconstructionPlanArtifacts.ReadDocumentAsync(RequireSameKeyPlan(invocation.Options)).ConfigureAwait(false);
			var execution = await CliSameKeyReconstructionExecutor.ApplyAsync(document, CliWorkspace.Open(invocation.Options), RequireOutput(invocation.Options, "patch repair apply")).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = execution.Success, execution = CreateSameKeyExecutionProjection(execution) },
				() => FormatSameKeyExecution(execution));
			return execution.Success ? 0 : 2;
		}
		if (command.Length >= 4 && command[0] == "import" && command[1] == "batch" && command[2] == "inspect")
		{
			EnsureBatchImportInspectOptions(invocation.Options);
			var build = await CliBatchImportPlanArtifacts
				.BuildAsync(invocation.Command.Skip(3).ToArray(), addToProfile: null)
				.ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, batch = CreateBatchImportPlanProjection(build.Document) },
				() => FormatBatchImportInspection(build.Document));
			return 0;
		}
		if (command.Length >= 4 && command[0] == "import" && command[1] == "batch" && command[2] == "plan")
		{
			EnsureBatchImportPlanOptions(invocation.Options);
			var output = RequireOutput(invocation.Options, "import batch plan");
			var profileTarget = await ResolveImportProfileTargetAsync(invocation.Options).ConfigureAwait(false);
			var build = await CliBatchImportPlanArtifacts
				.BuildAsync(invocation.Command.Skip(3).ToArray(), profileTarget)
				.ConfigureAwait(false);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(build.Document), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, output = Path.GetFullPath(output), batch = CreateBatchImportPlanProjection(build.Document) },
				() => FormatBatchImportPlan(build.Document, Path.GetFullPath(output)));
			return 0;
		}
		if (Matches(command, "import", "batch", "validate"))
		{
			EnsureBatchImportValidateOptions(invocation.Options);
			var document = await CliBatchImportPlanArtifacts.ReadDocumentAsync(RequireBatchImportPlan(invocation.Options)).ConfigureAwait(false);
			var validation = await CliBatchImportPlanArtifacts.ValidateAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = validation.IsValid, validation = CreateBatchImportValidationProjection(validation) },
				() => FormatBatchImportValidation(validation));
			return validation.IsValid ? 0 : 2;
		}
		if (Matches(command, "import", "batch", "apply"))
		{
			EnsureBatchImportApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException("BatchImportApplyConfirmationRequired", "import batch apply 会依次写入多个 Mod；请在人工确认后显式传入 --confirm。 ");
			var document = await CliBatchImportPlanArtifacts.ReadDocumentAsync(RequireBatchImportPlan(invocation.Options)).ConfigureAwait(false);
			var execution = await CliBatchImportExecutor.ApplyAsync(document, CliWorkspace.Open(invocation.Options)).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = execution.Success, execution = CreateBatchImportExecutionProjection(execution) },
				() => FormatBatchImportExecution(execution));
			return execution.Success ? 0 : execution.Status == "validation-failed" ? 2 : 1;
		}
		if (command.Length == 3 && command[0] == "import" && command[1] == "inspect")
		{
			EnsureNoExplicitOutput(invocation.Options);
			var inspection = await CliImportPlanArtifacts.InspectAsync(invocation.Command[2]).ConfigureAwait(false);
			Emit(invocation.Options, new { import = CliProjections.CreateImportPlanProjection(inspection.Import), source = inspection.Source, sourceFingerprint = inspection.SourceFingerprint, importFingerprint = inspection.ImportFingerprint }, () => FormatImportPlan(inspection.Import));
			return 0;
		}
		if (command.Length == 3 && command[0] == "import" && command[1] == "plan")
		{
			EnsureNoPlanOrConfirm(invocation.Options, "import plan");
			var output = RequireOutput(invocation.Options, "import plan");
			var inspection = await CliImportPlanArtifacts.InspectAsync(invocation.Command[2]).ConfigureAwait(false);
			var profileTarget = await ResolveImportProfileTargetAsync(invocation.Options).ConfigureAwait(false);
			var document = CliImportPlanArtifacts.CreateDocument(inspection, profileTarget);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(document), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, output = Path.GetFullPath(output), schema = document.Schema, version = document.Version, sourceFingerprint = document.SourceFingerprint, importFingerprint = document.ImportFingerprint, addToProfile = document.AddToProfile },
				() => $"已导出可验证导入计划：{Path.GetFullPath(output)}" + (document.AddToProfile is null ? string.Empty : $"；导入后将加入配置：{document.AddToProfile.ProfileName}。"));
			return 0;
		}
		if (Matches(command, "import", "validate"))
		{
			EnsureValidateOptions(invocation.Options);
			var document = await CliImportPlanArtifacts.ReadDocumentAsync(RequirePlan(invocation.Options)).ConfigureAwait(false);
			var workspace = CliWorkspace.Open(invocation.Options);
			var validation = await CliImportValidator.ValidateAsync(document, workspace).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = validation.IsValid, validation = CreateImportValidationProjection(validation) },
				() => FormatImportValidation(validation));
			return validation.IsValid ? 0 : 2;
		}
		if (Matches(command, "import", "apply"))
		{
			EnsureApplyOptions(invocation.Options);
			if (!invocation.Options.Confirm)
				throw new CliUserException("ImportApplyConfirmationRequired", "import apply 会写入 Mod 库；请在人工确认后显式传入 --confirm。");
			var document = await CliImportPlanArtifacts.ReadDocumentAsync(RequirePlan(invocation.Options)).ConfigureAwait(false);
			var workspace = CliWorkspace.Open(invocation.Options);
			var validation = await CliImportValidator.ValidateAsync(document, workspace).ConfigureAwait(false);
			if (!validation.IsValid)
			{
				Emit(invocation.Options,
					new { ok = false, validation = CreateImportValidationProjection(validation) },
					() => FormatImportValidation(validation));
				return 2;
			}
			var libraryRoot = validation.Target.LibraryRoot;
			if (validation.CurrentInspection is null || string.IsNullOrWhiteSpace(libraryRoot) || string.IsNullOrWhiteSpace(workspace.ManagerRoot))
				throw new CliUserException("ImportApplyValidationIncomplete", "导入验证未提供可执行的来源或目标库。请重新运行 import validate。");

			var paths = new StoragePaths(workspace.ManagerRoot, libraryRoot);
			try
			{
				await using var lease = await CoreServices.CreateLibraryWriteLeaseProvider()
					.AcquireAsync(paths.ModsDirectory)
					.ConfigureAwait(false);
				// A second validation occurs while the cross-process lease is held. It
				// closes the window between initial validate and the actual library write.
				validation = await CliImportValidator.ValidateAsync(document, workspace).ConfigureAwait(false);
				if (!validation.IsValid || validation.CurrentInspection is null)
				{
					Emit(invocation.Options,
						new { ok = false, validation = CreateImportValidationProjection(validation) },
						() => FormatImportValidation(validation));
					return 2;
				}
				var execution = CoreServices.CreateModImportExecutionService(paths);
				var current = validation.CurrentInspection.Source;
				var result = string.Equals(current.Kind, "archive", StringComparison.Ordinal)
					? await execution.ImportArchiveAsync(current.EffectivePath).ConfigureAwait(false)
					: await execution.ImportFolderAsync(current.EffectivePath).ConfigureAwait(false);
				CliImportProfileAddition? profileAddition = null;
				try
				{
					profileAddition = await CliImportProfileIntegration
						.AddAsync(paths, document.AddToProfile, GetImportedNodeIds(result))
						.ConfigureAwait(false);
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
				{
					Emit(invocation.Options,
						new
						{
							ok = false,
							status = "post-commit-incomplete",
							partial = CreateImportExecutionProjection(result, libraryRoot, profileAddition),
							error = new { code = "ImportProfilePostCommitIncomplete", message = exception.Message },
						},
						() => $"Mod 文件已导入，但导入后加入配置未完成：{exception.Message}");
					return 1;
				}
				Emit(invocation.Options,
					new { ok = true, applied = CreateImportExecutionProjection(result, libraryRoot, profileAddition) },
					() => FormatImportExecution(result, libraryRoot, profileAddition));
				return 0;
			}
			catch (ModImportPostCommitException exception)
			{
				Emit(invocation.Options,
					new { ok = false, status = "post-commit-incomplete", partial = CreateImportExecutionProjection(exception.PartialResult, libraryRoot, null), error = new { code = "ImportPostCommitIncomplete", message = exception.InnerException?.Message ?? exception.Message } },
					() => $"Mod 文件已导入，但默认选项状态未完成：{exception.InnerException?.Message ?? exception.Message}");
				return 1;
			}
			catch (LibraryWriteLeaseUnavailableException exception)
			{
				throw new CliUserException("LibraryWriteBusy", $"目标 Mod 库正被另一条 CLI 写入操作占用：{exception.LibraryRoot}。请等待当前操作完成后重试。");
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or DirectoryNotFoundException or FileNotFoundException)
			{
				throw new CliUserException("ImportApplyFailed", $"导入未完成：{exception.Message}");
			}
		}
		if (command.Length is 2 or 3 && command[0] == "profile" && command[1] == "show")
		{
			EnsureNoExplicitOutput(invocation.Options);
			var (workspace, state) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			var selector = invocation.Command.Count == 3 ? invocation.Command[2] : null;
			var profile = CliProjections.ResolveProfile(state.Snapshot.Profiles, state.Snapshot.ActiveProfileId, selector);
			Emit(invocation.Options, new { profile = CliProjections.CreateProfileProjection(profile, workspace, state), issues = state.ReadIssues }, () => FormatProfile(profile, state));
			return 0;
		}
		if (Matches(command, "context", "export"))
		{
			var output = RequireOutput(invocation.Options, "context export");
			var (workspace, state) = await LoadLibraryAsync(invocation.Options).ConfigureAwait(false);
			var context = CliProjections.CreateContext(workspace, state);
			await CliOutput.WriteExplicitFileAsync(output, CliOutput.ToJson(context), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options, new { ok = true, output = Path.GetFullPath(output), protocolVersion = CliProjections.ProtocolVersion }, () => $"已导出只读 AI 上下文：{Path.GetFullPath(output)}");
			return 0;
		}
		if (Matches(command, "agent", "skills", "list"))
		{
			EnsureNoExplicitOutput(invocation.Options);
			var skills = CliSkillCatalog.ListCapabilitySkills()
				.Select(skill => new { name = skill.Name, directoryName = skill.DirectoryName, description = skill.Description })
				.ToArray();
			Emit(invocation.Options, new { count = skills.Length, skills }, () => "可安装 Agent Skills：" + Environment.NewLine + string.Join(Environment.NewLine, skills.Select(skill => $"- {skill.name} → {skill.directoryName}：{skill.description}")));
			return 0;
		}
		if (command.Length is 3 or 4 && command[0] == "agent" && command[1] == "skills" && command[2] == "export")
		{
			EnsureNoPlanOrConfirm(invocation.Options, "agent skills export");
			var output = RequireOutput(invocation.Options, "agent skills export");
			var selected = command.Length == 4 ? new[] { command[3] } : null;
			var export = await CliSkillExporter.ExportAsync(output, selected, invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options,
				new { ok = true, outputDirectory = export.OutputDirectory, manifestPath = export.ManifestPath, skills = export.Skills, protocolVersion = CliProjections.ProtocolVersion },
				() => $"已导出 {export.Skills.Count} 个 Agent Skill：{export.OutputDirectory}");
			return 0;
		}
		if (Matches(command, "agent", "skill", "list"))
		{
			EnsureNoExplicitOutput(invocation.Options);
			var skills = CliSkillCatalog.ListCapabilitySkills()
				.Select(skill => new { name = skill.Name, description = skill.Description })
				.ToArray();
			Emit(invocation.Options, new { count = skills.Length, skills, compatibilityAlias = "agent skills list" }, () => "可用 Agent Skill：" + Environment.NewLine + string.Join(Environment.NewLine, skills.Select(skill => $"- {skill.name}：{skill.description}")));
			return 0;
		}
		if (command.Length == 4 && command[0] == "agent" && command[1] == "skill" && command[2] == "export")
		{
			EnsureNoPlanOrConfirm(invocation.Options, "agent skill export");
			var output = RequireOutput(invocation.Options, "agent skill export");
			var definition = CliSkillCatalog.ResolveCapability(invocation.Command[3]);
			var content = CliSkillCatalog.GetContent(definition.Name);
			await CliOutput.WriteExplicitFileAsync(output, content, invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options, new { ok = true, skill = definition.Name, output = Path.GetFullPath(output), protocolVersion = CliProjections.ProtocolVersion }, () => $"已导出 Agent Skill（{definition.Name}）：{Path.GetFullPath(output)}");
			return 0;
		}
		if (Matches(command, "agent", "skill"))
		{
			EnsureNoPlanOrConfirm(invocation.Options, "agent skill");
			var output = RequireOutput(invocation.Options, "agent skill");
			await CliOutput.WriteExplicitFileAsync(output, AgentSkillTemplate.Create(), invocation.Options.Overwrite).ConfigureAwait(false);
			Emit(invocation.Options, new { ok = true, skill = "cli-router", output = Path.GetFullPath(output), protocolVersion = CliProjections.ProtocolVersion }, () => $"已导出 Agent Skill 路由器：{Path.GetFullPath(output)}");
			return 0;
		}

		if (command.Length is 3 or 4 && command[0] == "source" && command[1] == "physbone")
		{
			// 把源模型的弹簧骨数据落成运行时能直接读的两份文件：
			//   hd2_spring_rig.bin        —— 定长二进制，运行时兼容层读它
			//   physbone-container.bin    —— HD2PBX01 容器（后续嵌进 patch 的 .gpu_resources）
			// 单独成命令是为了能"只看这一件事"：容器格式出错时不必跑完整导入。
			var vpkPath = invocation.Command[2];
			if (!File.Exists(vpkPath))
				throw new CliUserException("VpkNotFound", $"找不到 VPK 文件：{vpkPath}");
			var stem = command.Length == 4 ? invocation.Command[3] : null;
			var target = RequireOutput(invocation.Options, "source physbone");
			var directory = Path.GetFullPath(target);
			Directory.CreateDirectory(directory);

			var inspection = SourceModelInspector.Inspect(vpkPath, stem);
			if (inspection.JiggleBones.Count == 0)
				throw new CliUserException("PhysBoneEmpty", "这个模型没有 jigglebone，没有可迁移的物理骨骼数据。");

			var rig = PhysBoneSpringRig.Serialize(inspection.JiggleBones);
			var container = PhysBoneContainer.Build([new PhysBoneContainer.Entry("hd2_spring_rig.bin", rig)]);

			var rigPath = Path.Combine(directory, "hd2_spring_rig.bin");
			var containerPath = Path.Combine(directory, "physbone-container.bin");
			if (!invocation.Options.Overwrite)
			{
				foreach (var path in new[] { rigPath, containerPath })
					if (File.Exists(path))
						throw new CliUserException("OutputExists", $"输出文件已存在：{path}（用 --overwrite 覆盖）");
			}

			await File.WriteAllBytesAsync(rigPath, rig).ConfigureAwait(false);
			await File.WriteAllBytesAsync(containerPath, container).ConfigureAwait(false);

			Emit(
				invocation.Options,
				new
				{
					ok = true,
					model = inspection.ModelPath,
					jiggleBones = inspection.JiggleBones.Count,
					rigBytes = rig.Length,
					containerBytes = container.Length,
					rig = rigPath,
					container = containerPath,
				},
				() => $"源模型：{inspection.ModelPath}{Environment.NewLine}"
					+ $"  jiggle 骨：{inspection.JiggleBones.Count} 根{Environment.NewLine}"
					+ $"  弹簧 rig：{rig.Length} 字节 → {rigPath}{Environment.NewLine}"
					+ $"  HD2PBX01 容器：{container.Length} 字节 → {containerPath}");
			return 0;
		}

		if (command.Length == 2 && command[0] == "physbone" && command[1] == "repair-library")
		{
			// 全库兜底：把每个 **standard** mod 的模型 patch 都补上物理参数容器。
			//
			// 为什么需要这道闸：patch 会被**多处重建**（护甲标准化、装饰合并、头盔合并、应用为 RE2310…），
			// 每一次都是"按条目重新写一个 patch"，尾部附加的容器不会跟过去。逐点打补丁永远追不完，
			// 所以在"要交付给游戏"的边界上统一补一次——幂等，没有 jiggle 骨的 mod 自动跳过。
			var repairWorkspace = CliWorkspace.Open(invocation.Options);
			if (repairWorkspace.LibraryRoot is null)
				throw new CliUserException("LibraryRequired", "请用 --library 指定 Mod 库目录。");

			var libraryJson = Path.Combine(repairWorkspace.LibraryRoot, "library.json");
			if (!File.Exists(libraryJson))
				throw new CliUserException("LibraryNotInitialized", $"库里没有 library.json：{libraryJson}");

			var repaired = new List<object>();
			var skipped = new List<object>();
			var failures = new List<object>();
			using (var document = JsonDocument.Parse(await File.ReadAllTextAsync(libraryJson).ConfigureAwait(false)))
			{
				if (!document.RootElement.TryGetProperty("nodes", out var nodes))
					throw new CliUserException("LibraryNotInitialized", "library.json 里没有 nodes。");

				foreach (var node in nodes.EnumerateObject())
				{
					var value = node.Value;
					var kind = value.TryGetProperty("metadata", out var metadata) && metadata.TryGetProperty("kind", out var kindElement)
						? kindElement.GetString()
						: null;
					if (!string.Equals(kind, "standard", StringComparison.OrdinalIgnoreCase))
						continue;   // option（材质等）不需要；它们没有 Unit

					var relativePath = value.TryGetProperty("relativePath", out var relElement) ? relElement.GetString() : null;
					if (string.IsNullOrWhiteSpace(relativePath))
						continue;
					var modDirectory = Path.Combine(repairWorkspace.LibraryRoot, relativePath);
					if (!Directory.Exists(modDirectory))
						continue;

					try
					{
						// 来源交给 embedder 自己找：转换期产出的 physbone-rig.bin 优先（带链根锚点），
						// 其次目录里唯一的 .vpk。这里以前取"第一个 *.vpk"，多 VPK 的包会选错模型。
						var outcome = await PhysBoneContainerEmbedder
							.EmbedAsync(null, modDirectory, CancellationToken.None)
							.ConfigureAwait(false);
						if (outcome.Reason is not null)
							skipped.Add(new { mod = relativePath, reason = outcome.Reason });
						else
							repaired.Add(new
							{
								mod = relativePath,
								bones = outcome.BoneCount,
								patches = outcome.PatchCount,
								addedBytes = outcome.AddedBytes,
								replaced = outcome.AlreadyPresent,
								rigSource = outcome.RigSource,
							});
					}
					catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException)
					{
						failures.Add(new { mod = relativePath, error = exception.Message });
					}
				}
			}

			if (invocation.Options.Json)
			{
				Emit(invocation.Options, new { ok = failures.Count == 0, repaired, skipped, failures }, () => string.Empty);
			}
			else
			{
				foreach (var item in repaired)
					Console.WriteLine($"✔ {item}");
				foreach (var item in skipped)
					Console.WriteLine($"· 跳过 {item}");
				foreach (var item in failures)
					Console.Error.WriteLine($"✗ 失败 {item}");
				Console.WriteLine($"完成：修复 {repaired.Count} 个、跳过 {skipped.Count} 个、失败 {failures.Count} 个。");
			}

			return failures.Count == 0 ? 0 : 1;
		}
		if (command.Length is 3 or 4 && command[0] == "physbone" && command[1] == "embed-mod")
		{
			// 给**整个 Mod 目录**嵌物理参数：根 / vpk2patch/ / Overwrite/ 三处的、含 Unit 的 patch 都会嵌。
			// 为什么要覆盖三处：Overwrite 是在 vpk2patch 产物上**重新构建**出来的，尾部容器不会自动跟过去——
			// 只在转换产物上嵌，等于交付给游戏的那一份没有参数。
			//
			// 用法：hd2mod physbone embed-mod <mod 目录> [<来源 vpk 或 rig 文件>] [--json]
			// 来源可省略：转换期产出的 physbone-rig.bin 优先，其次目录里唯一的 .vpk。
			var embedModDirectory = Path.GetFullPath(command[2]);
			var embedModSource = command.Length == 4 ? Path.GetFullPath(command[3]) : null;
			var embedModOutcome = await PhysBoneContainerEmbedder
				.EmbedAsync(embedModSource, embedModDirectory, CancellationToken.None)
				.ConfigureAwait(false);

			if (invocation.Options.Json)
			{
				Emit(invocation.Options, new
				{
					// ⚠️ 这里**不能**写成 `Embedded || Reason is not null`：那等于"跳过也算成功"，
					// 于是"这个 mod 没有物理参数"在调用方看来和"已经嵌好了"完全一样，用户一个字都看不到。
					ok = embedModOutcome.Embedded,
					embedded = embedModOutcome.Embedded,
					replaced = embedModOutcome.AlreadyPresent,
					bones = embedModOutcome.BoneCount,
					patches = embedModOutcome.PatchCount,
					addedBytes = embedModOutcome.AddedBytes,
					rigSource = embedModOutcome.RigSource,
					reason = embedModOutcome.Reason,
				}, () => string.Empty);
			}
			else if (embedModOutcome.Reason is not null)
			{
				Console.WriteLine($"跳过：{embedModOutcome.Reason}");
			}
			else
			{
				Console.WriteLine($"已嵌入物理参数：{embedModOutcome.PatchCount} 个 patch，"
					+ $"{embedModOutcome.BoneCount} 根骨，新增 {embedModOutcome.AddedBytes:N0} 字节"
					+ (embedModOutcome.AlreadyPresent ? "（替换了旧容器）" : string.Empty)
					+ (embedModOutcome.RigSource is null ? string.Empty : $"，参数来自 {embedModOutcome.RigSource}"));
			}

			return 0;
		}
		if (command.Length is 4 or 5 && command[0] == "physbone" && command[1] == "embed")
		{
			// 把源模型的 jigglebone 参数作为 HD2PBX01 容器嵌进**成品** patch 的 `.gpu_resources` 末尾。
			//
			// 为什么必须放在"成品阶段"（转换之后、交给游戏之前）：
			//   转换输出还要经过导入 / `vpk rekey`，那两步把 `.gpu_resources` 当作受管的 GPU 数据流，
			//   尾部多出来的裸字节会让它们的记账对不上——实测症状是**材质整体投递失败**（面部品红）。
			//   所以转换阶段保持纯净，注入是最后一步、幂等的一步（重复执行不会层层叠加）。
			//
			// 用法：hd2mod physbone embed <patch_0> <来源 vpk> [模型名] [--output <目录>]
			var embedPatch = Path.GetFullPath(command[2]);
			var embedVpk = Path.GetFullPath(command[3]);
			if (!File.Exists(embedPatch))
				throw new CliUserException("PatchNotFound", $"找不到 patch 文件：{embedPatch}");
			if (!File.Exists(embedVpk))
				throw new CliUserException("VpkNotFound", $"找不到 VPK 文件：{embedVpk}");

			var embedGpu = embedPatch + ".gpu_resources";
			if (!File.Exists(embedGpu))
				throw new CliUserException("GpuResourcesMissing", $"patch 旁边没有 .gpu_resources：{embedGpu}");

			var embedStem = command.Length == 5 ? command[4] : null;
			// 第三个参数既可以是**来源 VPK**（按源模型重新导出参数），也可以直接是一份 **rig 文件**
			// （`source physbone` 产出的 hd2_spring_rig.bin / %LOCALAPPDATA% 里那份）——
			// 后者用于"源 VPK 已不在手边"或"想原样带上当前调好的参数"的场合。
			byte[] embedRig;
			string embedModelLabel;
			var embedIsRigFile = embedVpk.EndsWith(".bin", StringComparison.OrdinalIgnoreCase);
			if (embedIsRigFile)
			{
				embedRig = await File.ReadAllBytesAsync(embedVpk).ConfigureAwait(false);
				if (embedRig.Length < 8 || embedRig[0] != (byte)'H' || embedRig[1] != (byte)'D'
					|| embedRig[2] != (byte)'2' || embedRig[3] != (byte)'S')
				{
					throw new CliUserException("RigFileInvalid",
						$"{embedVpk} 不是裸 rig（应以 HD2SRG01 开头）。要么给 VPK，要么给 source physbone 产出的 rig。");
				}
				embedModelLabel = $"{Path.GetFileName(embedVpk)}（裸 rig 文件）";
			}
			else
			{
				var embedInspection = SourceModelInspector.Inspect(embedVpk, embedStem);
				if (embedInspection.JiggleBones.Count == 0)
					throw new CliUserException("NoJiggleBones",
						$"源模型 {embedInspection.ModelPath} 没有 jigglebone，没有必要注入。");
				embedRig = PhysBoneSpringRig.Serialize(embedInspection.JiggleBones);
				embedModelLabel = $"{embedInspection.ModelPath}（jiggle 骨 {embedInspection.JiggleBones.Count} 根）";
			}

			// --output：写一份副本（不动原件），便于对照实验
			var embedOut = invocation.Options.Output;
			if (!string.IsNullOrWhiteSpace(embedOut))
			{
				var embedDir = Path.GetFullPath(embedOut);
				Directory.CreateDirectory(embedDir);
				var embedPatchCopy = Path.Combine(embedDir, Path.GetFileName(embedPatch));
				var embedGpuCopy = Path.Combine(embedDir, Path.GetFileName(embedGpu));
				File.Copy(embedPatch, embedPatchCopy, overwrite: true);
				File.Copy(embedGpu, embedGpuCopy, overwrite: true);
				embedPatch = embedPatchCopy;
				embedGpu = embedGpuCopy;
			}

			var embedCarrier = await File.ReadAllBytesAsync(embedGpu).ConfigureAwait(false);
			var embedClean = PhysBoneContainer.StripIfPresent(embedCarrier, out var embedHad).ToArray();
			var embedCombined = PhysBoneContainer.AppendTo(
				embedClean,
				[new PhysBoneContainer.Entry("hd2_spring_rig.bin", embedRig)]);
			await File.WriteAllBytesAsync(embedGpu, embedCombined).ConfigureAwait(false);

			Console.WriteLine($"来源：{embedModelLabel} → rig {embedRig.Length:N0} 字节");
			Console.WriteLine($"容器：{embedClean.Length:N0} → {embedCombined.Length:N0} 字节"
				+ $"（新增 {embedCombined.Length - embedClean.Length:N0}；替换了旧容器：{(embedHad ? "是" : "否")}）");
			Console.WriteLine($"已写入：{embedGpu}");
			return 0;
		}
		if (command.Length is 3 or 4 && command[0] == "source" && command[1] == "inspect")
		{
			var vpkPath = invocation.Command[2];
			if (!File.Exists(vpkPath))
				throw new CliUserException("VpkNotFound", $"找不到 VPK 文件：{vpkPath}");

			var stem = command.Length == 4 ? invocation.Command[3] : null;
			var inspection = SourceModelInspector.Inspect(vpkPath, stem);
			if (string.IsNullOrWhiteSpace(invocation.Options.Output))
			{
				Emit(invocation.Options, new { ok = true, inspection }, () => FormatSourceModelInspection(inspection));
			}
			else
			{
				var output = Path.GetFullPath(invocation.Options.Output);
				await CliOutput.WriteExplicitFileAsync(
					output,
					CliOutput.ToJson(new { ok = true, inspection }),
					invocation.Options.Overwrite).ConfigureAwait(false);
				Emit(invocation.Options, new { ok = true, output, inspection },
					() => FormatSourceModelInspection(inspection) + Environment.NewLine + $"已写出 JSON 报告：{output}");
			}
			return 0;
		}

		if (command[0] == "vpk2patch")
		{
			EnsureHeadMergeConsent(invocation.Options);
			// 一条命令、整批进队、逐个出 patch、**自动识别类型**。
			//
			// 为什么必须是"一批"：
			//   · 材质 VPK 里没有几何，而 matcap 的平均色要按三角形面积加权算 —— 模型在队列里就算得出来；
			//   · 模型 VPK 里没有材质，而 Unit 必须引用正确的材质 id —— 材质在队列里就解析得出来。
			// 整批构成**解析集合**，但**产出仍然是"每个 VPK 一个 patch"**，谁也不替谁多带东西。
			//
			// 为什么只有一条命令：用户/agent 不该需要先判断"这个 VPK 是模型还是材质"。
			// 含 `.mdl` → 出 unit patch；只有 `.vmt`/`.vtf` → 出材质/贴图 patch。
			if (command.Length < 2 && string.IsNullOrWhiteSpace(invocation.Options.VpkList))
				throw new CliUserException("VpkRequired",
					"用法：hd2mod vpk2patch <vpk1> [<vpk2> ...] --output <目录> "
					+ "[--avatar-toc <avatar Unit 的 TocData>] [--game-data <游戏 data 目录>] "
					+ "[--material-source <目录或 VPK>] [--components merge|all|none|<名字,...>] [--json] "
					+ "（VPK 多到命令行放不下时用 --vpk-list <清单文件>，每行一个路径）");

			var outputRoot = RequireOutput(invocation.Options, "vpk2patch");
			var vpkPaths = new List<string>();
			var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			// 清单文件与位置参数合起来用：清单解决"命令行太长"，位置参数保持原来的用法。
			foreach (var path in command.Skip(1).Concat(ReadPathList(invocation.Options.VpkList, "--vpk-list")))
			{
				if (!File.Exists(path))
					throw new CliUserException("VpkNotFound", $"找不到 VPK 文件：{path}");
				if (seenPaths.Add(Path.GetFullPath(path)))
					vpkPaths.Add(Path.GetFullPath(path));
			}

			// 前置条件**一次报全**（见 EnsureVpk2PatchPrerequisitesAsync）。
			//
			// 放在**输入校验之后**：先确认 VPK 文件真的在（那是"你给的路径不对"），
			// 再谈环境缺什么（那是"你的机器还没准备好"）。两件事混在一起报，
			// agent 会先去补环境，而它其实只是路径打错了。
			await EnsureVpk2PatchPrerequisitesAsync(invocation.Options, vpkPaths, CancellationToken.None).ConfigureAwait(false);

			// 逐 VPK 的类型清单：`<绝对路径>\t model|material`，每行一个。
			//
			// 为什么需要它（而不是只用 `--treat-as`）：一次"整批转换"里模型和材质包是**混着**的，
			// 而 `--treat-as` 会作用于这次调用的**每一个**输入。混着传 `model` 会把材质包当角色转
			// （死在 `MDL 骨骼数量异常：0`）；不传又会把"塞了展示模型的材质包"当角色。
			// 规划阶段（`--dry-run` 的 `modelGroups`）本来就知道每个 VPK 是什么，这里把那份结论接住。
			var forcedTypes = ReadTreatAsList(invocation.Options.TreatAsList, seenPaths);

			// `--material-source` 只**扩大解析集合**（比如指到 L4D2 的 addons 目录去找贴图），
			// 不改变"每个 VPK 各出一个 patch"这件事。
			var extraPaths = new List<string>();
			if (!string.IsNullOrWhiteSpace(invocation.Options.MaterialSource))
			{
				var entries = invocation.Options.MaterialSource
					.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
				extraPaths.AddRange(SourceMaterialSource.EnumerateDirectoryVpks(entries.Where(Directory.Exists)));
				extraPaths.AddRange(entries.Where(File.Exists));
			}

			// 解析集合也可以来自清单文件：一次导入上百个 VPK 时，路径拼进命令行会超掉
			// Windows 的 32767 上限（报「文件名或扩展名太长」）。
			extraPaths.AddRange(ReadPathList(invocation.Options.MaterialSourceList, "--material-source-list"));

			// `--dry-run`：只算"哪些能转、哪些跳过、哪些是同一个模型"。
			// 管理器必须先知道这件事才能画进度、才能解释"为什么只导入了一部分"。
			if (invocation.Options.DryRun)
			{
				var plan = VpkImportPlanner.Plan(vpkPaths, extraPaths);
				Emit(invocation.Options,
					new
					{
						ok = true,
						dryRun = true,
						queue = vpkPaths,
						convertible = plan.Convertible.Select(ProjectVpkImportCandidate).ToArray(),
						skipped = plan.Skipped.Select(ProjectVpkImportCandidate).ToArray(),
						// 「模型主体 → 它的材质包」：整合包里有几套角色时，管理器按这个分组逐个转换，
						// 每组各用一份命名空间与解析集合（否则几套角色会串材质、也没法共存）。
						modelGroups = plan.Groups.Select(group => new
						{
							model = group.ModelVpkPath,
							name = group.DisplayName,
							idNamespace = group.IdNamespaceSource,
							materials = group.MaterialVpkPaths,
							materialProblem = group.MissingBaseTextures.Count == 0 ? null : MissingBaseTexture.Describe(group.MissingBaseTextures),
						}).ToArray(),
						unassignedMaterials = plan.UnassignedMaterials,
					},
					() => FormatVpkImportPlan(plan));
				return 0;
			}

			// 组件开关包只用于**识别开关**，不进解析集合（见下）。分主体转换时开关包在别的组里，
			// 所以调用方用清单把它们单独指过来。
			var switchScanPaths = extraPaths
				.Concat(ReadPathList(invocation.Options.ComponentSourceList, "--component-source-list"))
				.ToArray();

			// 组件开关包（`$no_draw` 覆盖）：既不能进解析集合，也不能当材质包转换。
			//
			// **必须从解析集合里剔除。** 开关包的 VMT 与真材质**裸名相同**（Manuka 用
			// `opt/同名.vmt`，橘雪莉直接覆盖同名路径），而 SourceMaterialSource 只按裸名索引、
			// 先到先得。开关包一旦排在前面，真材质会被顶成 `$no_draw`，那个部件就静默失去材质
			// ——不报错、不警告。实测今天只是侥幸（`附加材质\` 是子目录，排在同级文件之后）。
			var componentSwitches = VpkImportPlanner.FindComponentSwitches([.. vpkPaths, .. switchScanPaths]);
			var switchPaths = componentSwitches
				.Select(item => item.VpkPath)
				.ToHashSet(StringComparer.OrdinalIgnoreCase);
			var resolutionPaths = vpkPaths.Concat(extraPaths)
				.Where(path => !switchPaths.Contains(Path.GetFullPath(path)))
				.ToArray();

			var batch = SourceMaterialSource.Open(resolutionPaths);
			foreach (var failure in batch.Failures)
				Console.Error.WriteLine($"⚠️ 解析集合里这个包打不开：{failure}");
			if (componentSwitches.Count != 0)
			{
				Console.Error.WriteLine(
					$"ℹ️ 识别到 {componentSwitches.Count} 个组件开关包："
					+ $"{string.Join("、", componentSwitches.Select(item => item.DisplayName))}");
			}

			// matcap 的几何来源：队列里第一个**读得出来**的模型 VPK。没有就不烘（`$matcaptint ≥ 0.9`
			// 的材质会缺观感）。读不出来就换下一个：这里只是可选的观感来源，一个坏模型不该让整批转换失败。
			RetargetInputs? matcapModel = null;
			foreach (var path in vpkPaths)
			{
				try
				{
					using var probe = VpkArchive.Open(path);
					if (!probe.WithExtension("mdl").Any())
						continue;
					matcapModel = SourceRetargetPipeline.LoadSource(path, null);
					break;
				}
				catch (Exception exception) when (exception is IOException or InvalidDataException
					or InvalidOperationException or NotSupportedException or UnauthorizedAccessException
					or KeyNotFoundException or ArgumentException or IndexOutOfRangeException)
				{
					Console.Error.WriteLine($"⚠️ matcap 几何来源跳过 {Path.GetFileName(path)}：{exception.Message}");
				}
			}

			// 所有 patch 共用同一个头部模板：类型顺序一致，包之间不会因为顺序不同而难以比对。
			var headerTemplate = await LoadPatchHeaderTemplateAsync(invocation.Options).ConfigureAwait(false);

			var results = new List<VpkConversionOutcome>();
			var failures = new List<object>();
			var blockedMaterials = new List<(string Vpk, IReadOnlyList<MissingBaseTexture> Missing)>();
			var exitCode = 0;
			var queueIndex = 0;
			foreach (var path in vpkPaths)
			{
				queueIndex++;
				// 开关包不产出 patch（它的语义是"关掉某几块"，不是"提供资产"）。
				// 管理器不会把它排进转换队列（规划阶段就标成 ComponentSwitch），
				// 但直接命令行调用时它可能就在队列里——这时要明确说明，而不是产一个空包。
				if (switchPaths.Contains(Path.GetFullPath(path)))
					continue;

				Progress("queue", queueIndex - 1, vpkPaths.Count,
					$"正在转换 {queueIndex}/{vpkPaths.Count}：{Path.GetFileName(path)}");

				var directory = Path.Combine(Path.GetFullPath(outputRoot), SafeDirectoryName(Path.GetFileNameWithoutExtension(path)));
				try
				{
					var outcome = await ConvertVpkAsync(
						invocation, path, directory, batch,
						scopedMaterials: true, matcapModel, headerTemplate,
						treatAs: forcedTypes.TryGetValue(Path.GetFullPath(path), out var declaredType) ? declaredType : null,
						cancellationToken: default).ConfigureAwait(false);
					results.Add(outcome);
					// **退出码只表示"这次导入能不能用"**，不表示"有没有提示"。
					// 降级项（warnings）与"源侧本来就不绘制"（skipped）都放在 JSON 里由 UI 展示；
					// 把它们也算成失败，会让一次正常的转换永远返回 2，等于没有信号。
					//
					// 真正算失败的是两件事：
					//   · 这个 VPK **一个 patch 都没产出**（该有产出却没有）；
					//   · 有诊断，或素体登记失败。
					var produced = outcome.Package.TocPath is not null || outcome.Package.MaterialPackPath is not null;
					if (!produced || outcome.Package.Diagnostics.Count != 0 || outcome.RegistryError is not null)
						exitCode = 2;
				}
				catch (MissingBaseTexturesException exception)
				{
					blockedMaterials.Add((path, exception.Missing));
					failures.Add(new { vpk = path, error = exception.Message });
					exitCode = 2;
				}
				catch (CliUserException)
				{
					// 输入本身有问题（缺 `--avatar-toc` 之类）：整批都做不成，直接抛。
					throw;
				}
				catch (Exception exception) when (exception is IOException or InvalidDataException
					or InvalidOperationException or NotSupportedException or UnauthorizedAccessException
					or KeyNotFoundException or ArgumentException or IndexOutOfRangeException
					// ⚠️ 算术溢出与 AggregateException 也要按"单个 VPK 失败"处理。
					// 不接的话它会被顶层的兜底处理器抓住，报出一句
					// "One or more errors occurred. (Arithmetic operation resulted in an overflow.)"
					// —— 既没有位置也没有类型，用户和管理器都只能看到"转换 0 个"（实测 2026-11-04）。
					or OverflowException or AggregateException)
				{
					// 单个 VPK 失败**不拖垮整批**——这是契约里明确要求的。
					failures.Add(new { vpk = path, error = DescribeFailure(exception) });
					exitCode = 2;
				}
			}

			// 组件开关：把每个开关包翻译成 section 掩码，写进产出 patch 的目录（`components.json`）。
			//
			// 必须在**所有**转换之后：8 人包里有 8 个 survivor 各出一份 patch，同一个开关包对每一份
			// 都要解析一次，而每份的 `sections.json` 是它自己那份（偏移与 section 数都不同）。
			var switchReports = new List<object>();
			foreach (var outcome in results)
			{
				if (outcome.Package.TocPath is null)
					continue;
				var directory = Path.GetDirectoryName(outcome.Package.TocPath)!;
				try
				{
					var sectionsPath = Path.Combine(directory, HD2ModCore.Infrastructure.WardrobeSectionMapFile.FileName);
					if (!File.Exists(sectionsPath))
						continue;
					var sections = await HD2ModCore.Infrastructure.WardrobeSectionMapFile
						.ReadAsync(sectionsPath).ConfigureAwait(false);
					// 两个来源合成一张表：`XXX关.vpk` 里的 `$no_draw` 覆盖 + 模型自带的 `$BodyGroup` 变体。
					// 同一个开关两边都描述过一次是常态（Elise 6 个开关里 5 个材质掩码完全相同），
					// 由 Resolve 按掩码去重，名字优先取 bodygroup 那个（作者的 bodypart 名）。
					var definitions = new List<CliSectionGroupResolver.ComponentSwitchDefinition>();
					definitions.AddRange(componentSwitches.Select(item => new CliSectionGroupResolver.ComponentSwitchDefinition(
						item.DisplayName, Path.GetFileName(item.VpkPath), item.MaterialStems, SectionGroupSource.NoDraw)));
					definitions.AddRange(outcome.BodyGroupSwitches);
					var document = CliSectionGroupResolver.Resolve(definitions, sections);
					if (document.Groups.Count == 0 && document.Unmatched.Count == 0)
						continue;
					await HD2ModCore.Infrastructure.SectionGroupFile
						.WriteAsync(directory, document).ConfigureAwait(false);
					switchReports.Add(new
					{
						patch = Path.GetFileName(outcome.Package.TocPath),
						summary = CliSectionGroupResolver.Summarize(document),
						switches = document.Groups.Select(item => new
						{
							name = item.Name,
							source = item.SourceVpk,
							materials = item.Materials,
							sections = item.SectionCount,
							disabled = item.Members.Select(target => new { unit = target.Unit, sections = target.Sections }),
						}),
						unmatched = document.Unmatched.Select(item => new { name = item.Name, source = item.SourceVpk, reason = item.Reason }),
					});
				}
				catch (Exception exception) when (exception is IOException or InvalidDataException
					or UnauthorizedAccessException or InvalidOperationException)
				{
					// 开关表是可选的增强：写不出来不该让整次转换失败，但必须让人看得见。
					Console.Error.WriteLine($"⚠️ 没能产出 components.json（组件开关将不可用）：{exception.Message}");
				}
			}

			// 物理骨骼：把源模型的 jigglebone 参数封成 HD2PBX01 容器，追加到该 patch 的
			// `.gpu_resources` 末尾。
			//
			// ⚠️ 默认关闭，必须显式打开（环境变量 HD2_PHYSBONE_CONTAINER=1）。
			//
			// 为什么默认关：转换输出还要交给导入 / `vpk rekey` 继续处理，而那两步把
			// `.gpu_resources` 当作**受管的 GPU 数据流**。在转换阶段就往尾部追加 10752 字节，
			// 会让它们的记账对不上——实测症状是**材质整体投递失败**（面部变成品红占位、
			// 而头发与装饰正常）。对照数据：同一份输入，未追加的产物 gpu 31,487,430 字节、
			// 追加后 31,498,182 字节，出问题的正是后者。
			// ⇒ 容器应当在**交付阶段**再加（或由专门的一步合并），不在纯净的转换输出里。
			var physBoneEnabled = string.Equals(
				Environment.GetEnvironmentVariable("HD2_PHYSBONE_CONTAINER"),
				"1",
				StringComparison.Ordinal);
			var physBoneReports = new List<object>();
			foreach (var outcome in physBoneEnabled ? results : [])
			{
				if (outcome.Package.TocPath is null || string.IsNullOrWhiteSpace(outcome.MdlPath))
					continue;
				var gpuPath = outcome.Package.TocPath + ".gpu_resources";
				if (!File.Exists(gpuPath))
					continue;
				try
				{
					var stem = Path.GetFileNameWithoutExtension(outcome.MdlPath);
					var inspection = SourceModelInspector.Inspect(outcome.VpkPath, stem);
					if (inspection.JiggleBones.Count == 0)
						continue;
					if (!string.Equals(inspection.ModelPath, outcome.MdlPath, StringComparison.OrdinalIgnoreCase))
					{
						// 选错了模型就等于把别处的参数塞进这个 patch——宁可跳过也不要张冠李戴。
						Console.Error.WriteLine(
							$"⚠️ {Path.GetFileName(outcome.VpkPath)}：物理骨检查选中的模型是 {inspection.ModelPath}，"
							+ $"与转换用的 {outcome.MdlPath} 不一致，已跳过物理数据。");
						continue;
					}

					var rig = PhysBoneSpringRig.Serialize(inspection.JiggleBones);
					var carrier = await File.ReadAllBytesAsync(gpuPath).ConfigureAwait(false);
					// 先去掉可能已存在的旧容器，保证重复转换是幂等的（不会层层叠加）。
					var clean = PhysBoneContainer.StripIfPresent(carrier, out var hadContainer).ToArray();
					var combined = PhysBoneContainer.AppendTo(
						clean,
						[new PhysBoneContainer.Entry("hd2_spring_rig.bin", rig)]);
					await File.WriteAllBytesAsync(gpuPath, combined).ConfigureAwait(false);

					physBoneReports.Add(new
					{
						patch = Path.GetFileName(outcome.Package.TocPath),
						model = inspection.ModelPath,
						bones = inspection.JiggleBones.Count,
						rigBytes = rig.Length,
						containerBytes = combined.Length - clean.Length,
						replaced = hadContainer,
					});
				}
				catch (Exception exception) when (exception is IOException or InvalidDataException
					or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
				{
					Console.Error.WriteLine(
						$"⚠️ 没能写物理骨骼数据（{Path.GetFileName(outcome.VpkPath)}）：{exception.Message}");
				}
			}

			// 命名空间不传 == 退回"全库同名共享 id"。
			//
			// 这条警告是给**人和 agent**看的：管理器导入总会传 --id-namespace（整批共用），
			// 而直接调命令行的调用方很容易漏掉它，于是模型包和材质包分批转、
			// 两边算出的材质 id 不同 —— 现象是游戏里材质丢失/白模，而且包里看不出来。
			// 漏给一个空字符串也是漏，所以判空而不是判非 null。
			var resolvedIdNamespace = ResolveIdNamespace(invocation.Options);
			var conversionNotes = new List<string>();
			if (string.Equals(invocation.Options.HeadMerge, "on", StringComparison.OrdinalIgnoreCase))
			{
				// 这一条必须**显眼**：它产出的 sectional 不再遵守协议。
				//
				// 存储约定里 `sectional/` 放的是"标准 7 槽位素体 + 材质 patch 组"，
				// 所有加工（换甲 / section 开关 / 头身合并 / 材质开关）都该在编译阶段
				// 从 sectional 重新算进 `Overwrite/`。而 `--head-merge on` 会把合并**烘进
				// sectional 本体**：头的注册件当场从 slot0/layer0 挪到胸部层并留下 movedFrom。
				// 于是那份 patch 不再是标准件，后续一切以它为源 —— 属于协议外的产物。
				const string headMergeWarning =
					"--head-merge on 会把「头身合并」直接烘进 sectional 产物：那份 patch 不再是标准 7 槽位素体"
					+ "（头的注册件被挪到胸部层并留 movedFrom），属于**协议外**产物，后续换甲/编译都会以它为源。"
					+ "这是**实验 / 救急**功能，只允许在 CLI 里显式使用；不要用它给用户的库做常规处理，"
					+ "用之前必须明确告知用户「这会改动 sectional 本体、不安全」。";
				conversionNotes.Add(headMergeWarning);
				Console.Error.WriteLine("⚠️ " + headMergeWarning);
			}

			if (resolvedIdNamespace is null && results.Count != 0)
			{
				const string namespaceWarning =
					"这次转换没有命名空间（--id-namespace）：材质与贴图的 id 只由名字决定，"
					+ "会和库里任何其它没给命名空间的导入共用同一套 id。"
					+ "同一个模型的所有相关 VPK（模型包 + 它引用的材质包）必须一次性转换；"
					+ "分批转会让模型 patch 引用的材质 id 与材质 patch 写出的对不上，"
					+ "游戏里表现为材质丢失或白模，而产物本身看不出任何异常。";
				conversionNotes.Add(namespaceWarning);
				Console.Error.WriteLine("⚠️ " + namespaceWarning);
			}

			// ---- 部分成功必须显式说出来 ----------------------------------------------
			//
			// 退出码这一轮**保持 0**（管理器还按 exitCode != 0 判整批失败，切 4 要同步改它），
			// 所以"有东西没到位"只能靠字段表达。
			//
			// 为什么不能只靠 warnings：实测有人拿着 exit 0 + stdout 尾部几行 ⚠️ 就往下走了，
			// 直到自己写工具量贴图才发现少了一批材质。而 `Warnings` 里混着"主动降级"和
			// "本该有、结果没有"两件事 —— 后者会让部件消失，不能和前者平级。
			//
			// 口径沿用既有的三分法（见 VpkMaterialGap），不新增统计：
			//   · missing  ：连兜底都造不出来 ⇒ 部件会被移除（**partial**）
			//   · fallback ：用了兜底灰材质 ⇒ 部件在，但颜色/图案都不对（degraded）
			//   · noDraw   ：源侧要求不绘制 ⇒ 正常，不计入
			var missingMaterials = results
				.Select(outcome => new
				{
					vpk = outcome.VpkPath,
					count = outcome.Package.MaterialGap?.Missing.Count ?? 0,
					materials = outcome.Package.MaterialGap?.Missing ?? Array.Empty<string>(),
				})
				.Where(item => item.count > 0)
				.ToArray();
			var degradedMaterials = results
				.Select(outcome => new
				{
					vpk = outcome.VpkPath,
					count = outcome.Package.MaterialGap?.FallbackMaterials.Count ?? 0,
					materials = outcome.Package.MaterialGap?.FallbackMaterials ?? Array.Empty<string>(),
				})
				.Where(item => item.count > 0)
				.Concat(blockedMaterials.Select(item => new
				{
					vpk = item.Vpk, count = item.Missing.Count,
					materials = (IReadOnlyList<string>)item.Missing.Select(reference => reference.Material).ToArray(),
				}))
				.ToArray();
			var degradedWarnings = results.SelectMany(outcome => outcome.Package.Warnings)
				.Concat(blockedMaterials.Select(item => MissingBaseTexture.Describe(item.Missing))).ToArray();
			var missingTotal = missingMaterials.Sum(item => item.count);
			var degradedTotal = results.Sum(outcome => outcome.Package.MaterialGap?.FallbackMaterials.Count ?? 0);
			var partialText = missingTotal == 0 && degradedTotal == 0
				? string.Empty
				: Environment.NewLine + Environment.NewLine
					+ "⚠️ 部分成功："
					+ (missingTotal == 0 ? string.Empty : $"{missingTotal} 个源材质彻底缺失（部件会被移除）")
					+ (missingTotal != 0 && degradedTotal != 0 ? "、" : string.Empty)
					+ (degradedTotal == 0 ? string.Empty : $"{degradedTotal} 个只剩兜底灰材质（颜色/图案不对）")
					+ "。明细见 --json 的 missingMaterials / degradedMaterials。";

			Emit(invocation.Options,
				new
				{
					ok = exitCode == 0,
					// **partial = 有部件会消失。** 退出码仍是 0，agent 必须读这个字段。
					partial = missingTotal > 0,
					missingMaterials,
					degradedMaterials,
					missingBaseTextures = blockedMaterials.SelectMany(item => item.Missing.Select(reference =>
						new { vpk = item.Vpk, material = reference.Material, texture = reference.Texture })),
					warnings = degradedWarnings,
					output = Path.GetFullPath(outputRoot),
					queue = vpkPaths,
					resolutionSet = batch.VpkPaths,
					physBones = physBoneReports,
					// 命名空间：整批共用。写进报告是为了让"这个 Mod 的材质 id 凭什么这样"可回答——
					// 同一个来源包重转会得到同一个 token，换一个来源就得到另一套 id（这正是隔离的原理）。
					idNamespace = resolvedIdNamespace,
					// 转换参数：**唯一目的是让重构建能重跑出同一份产物**。
					// 重构建读的就是这一段（见 VpkConversionReport）：少了它，重构建只能猜默认值，
					// 猜错的表现是"重构建之后观感变了"，而没人会想到是参数丢了。
					conversion = new
					{
						components = invocation.Options.Components,
						matcap = invocation.Options.Matcap,
						matcapGain = invocation.Options.MatcapGain,
						cutout = invocation.Options.Cutout,
						albedoFactor = invocation.Options.AlbedoFactor,
						// 法线 Y 方向：只在**翻过**时写。"不翻"是默认值，写成 false 会让所有
						// 旧产物在重构建时多出一个参数、日志比对全变（见 VpkConversionSettings）。
						normalFlipY = invocation.Options.NormalFlipY == true ? true : (bool?)null,
						// **生成这份产物的转换器是什么时候构建的。**
						//
						// 存在的理由只有一个：回答"这份产物是不是旧代码做的"。
						// 实测代价（2026-11-03）：用户改了转换器行为、也点了重构建，
						// 但 MourningVeil 的 B3 那一包没被刷到（其余 11 包都刷了），
						// 于是连续三轮测试都在看 11-02 的旧产物，还在怀疑代码没生效。
						// 当时唯一的判断依据是文件 mtime，而 mtime 分不清"重构建过但内容没变"
						// 和"根本没重构建"。有了这个戳，比较一次就清楚。
						toolStamp = CliBuildStamp.Value,
					},
					notes = conversionNotes,
					matcapGeometry = matcapModel?.MdlPath,
					patches = results.Select(ProjectConversion).ToArray(),
					// 识别到但没产出 patch 的组件开关包（它们只描述"关什么"）。
					componentSwitchSources = componentSwitches
						.Select(item => new { name = item.DisplayName, vpk = Path.GetFileName(item.VpkPath), materials = item.MaterialStems })
						.ToArray(),
					componentSwitches = switchReports,
					failures,
				},
				() =>
				{
					var text = FormatVpk2Patch(results, failures, Path.GetFullPath(outputRoot), matcapModel?.MdlPath);
					// 报告里的提示也要出现在**人读的那份**输出里：命令行用户不会去看 JSON。
					var noteText = conversionNotes.Count == 0
						? string.Empty
						: Environment.NewLine + Environment.NewLine
							+ string.Join(Environment.NewLine, conversionNotes.Select(note => "⚠️ " + note));
					return text + noteText + partialText;
				});
			return exitCode;
		}

		if (command.Length >= 2 && command[0] == "vpk" && command[1] == "presets")
		{
			// 只读诊断：这个包里到底有几套材质（mdl 的 skin family 表），每套换哪几个槽位。
			// 与"产物"无关，所以不碰输出目录、不需要 game-data。
			return CliVpkPresets.Run(invocation);
		}

		if (command.Length >= 2 && command[0] == "vpk" && command[1] == "rekey")
		{
			// 把 vpk2patch 产出的 7 个 Unit 换到某件护甲自己的 Unit 键上，
			// 并把该护甲其余槽位用隐藏 Unit 顶掉。产物写进 Overwrite/（来源不动）。
			if (command.Length < 3)
				throw new CliUserException("ModRequired",
					"用法：hd2mod vpk rekey <Mod GUID 或前缀> [--archive-id <护甲归档>[,<头盔归档>]] "
					+ "[--output <临时目录>] --manager-root <管理器目录> --library <Mod库目录> --game-data <游戏 data 目录> --json");
			EnsureHeadMergeConsent(invocation.Options);
			var rekeyWorkspace = CliWorkspace.Open(invocation.Options);
			if (MergeHeadIntoArmour(invocation.Options))
			{
				Console.Error.WriteLine(
					"⚠️ 已按用户同意执行 --head-merge on（实验 / 不安全）：它改的是生效层（Overwrite）的形状，"
					+ "之后的换甲、section 开关、材质开关都会以它为输入。");
			}
			var rekeyTargets = string.IsNullOrWhiteSpace(invocation.Options.ArchiveId)
				? CliVpkRekey.DefaultTargetArchiveIds
				: invocation.Options.ArchiveId
					.Split([',', ';', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
					.ToArray();
			var rekeyResult = await CliVpkRekey.RunAsync(
				rekeyWorkspace,
				invocation.Command[2],
				rekeyTargets,
				invocation.Options.Output,
				ParseDisabledSections(invocation.Options.Disabled),
				MergeHeadIntoArmour(invocation.Options),
				default).ConfigureAwait(false);
			Emit(invocation.Options, CliVpkRekey.Project(rekeyResult), () => CliVpkRekey.Format(rekeyResult));
			return 0;
		}

		if (command.Length is 3 or 4 && command[0] == "source" && command[1] == "convert")
		{
			// ⚠️ 这是**旧路径**：模型专用，把用到的材质全部合并进一个材质包。
			//
			// 保留它的唯一理由是 M1/M2 对拍与调试——它能把"几何"与"材质"两条线分开看。
			// 管理器导入流程走 `vpk2patch`（一个 VPK 一个 patch，材质不合并）。
			// 它的行为已经冻结：不要在这里加新特性，新特性加到 `vpk2patch`。

			var vpkPath = invocation.Command[2];
			if (!File.Exists(vpkPath))
				throw new CliUserException("VpkNotFound", $"找不到 VPK 文件：{vpkPath}");
			if (string.IsNullOrWhiteSpace(invocation.Options.AvatarToc) || !File.Exists(invocation.Options.AvatarToc))
				throw new CliUserException("AvatarTocRequired", "请用 --avatar-toc 指定 HD2 avatar Unit 的 TocData 文件。");
			var output = RequireOutput(invocation.Options, "source convert");
			var workspace = CliWorkspace.Open(invocation.Options);
			var gameData = workspace.GameDataRoot
				?? throw new CliUserException("GameDataRequired", "转换需要 --game-data <游戏 data 目录>：外壳 Unit 从游戏本体读。");
			var stem = command.Length == 4 ? invocation.Command[3] : null;

			var inputs = SourceRetargetPipeline.LoadSource(vpkPath, stem);
			var rig = SourceRetargetPipeline.LoadRig(invocation.Options.AvatarToc, invocation.Options.BoneHash);
			var retarget = SourceRetargetPipeline.Run(inputs, rig);
			var avatar = HD2ModAdaptation.PatchReconstruction.UnitMesh.UnitMeshReader.ReadTransformInfoFromUnitToc(
				File.ReadAllBytes(invocation.Options.AvatarToc));

			var split = SourceSegmentation.Split(
				inputs.Model, inputs.Geometry, new BodyRegionResolver(rig), retarget.Resolved);

			// 配件处理。**默认 merge**：把配件并进它主导部位的那份本体，仍然出七份 Unit，
			// 但模型是完整的。
			//
			// 为什么默认不是"丢掉"：丢掉会让模型缺件，于是"材质对不对"和"Unit 注册对不对"
			// 两件事缠在一起，一件都查不了。默认 merge 先把材质这条路验干净。
			// 为什么默认也不是 all：几十个 Unit 要求游戏侧能正确注册并开关，那一层还没验证通过，
			// 而它的失败现象是"整件身体不见了"——那种失败会把材质的问题一起遮住。
			var wanted = invocation.Options.Components;
			IEnumerable<Segmentation.MeshGroup> selected;
			// 切分/合并自己看到的取舍（哪些部位没有固定本体、哪些变体没并进去）。
			// 这些是"产物看起来正常但模型缺了一块"的唯一线索，必须跟着报告走。
			//
			// merge 模式下只用合并给的说明：切分那句"部位 X 没有任何三角形"在补位成功之后
			// 就不再是结论（部位是有的，只是没长在固定 bodypart 里），留着会让通知里出现
			// 六条自相矛盾的告警。
			var segmentationNotes = new List<string>();
			if (string.IsNullOrWhiteSpace(wanted) || wanted.Equals("merge", StringComparison.OrdinalIgnoreCase))
			{
				var merged = SourceSegmentation.MergeComponentsIntoBodyParts(inputs.Geometry, split.Groups);
				segmentationNotes.AddRange(merged.Notes);
				selected = merged.Groups;
			}
			else if (wanted.Equals("none", StringComparison.OrdinalIgnoreCase))
			{
				segmentationNotes.AddRange(split.Diagnostics);
				selected = split.Groups.Where(group => group.Kind == MeshGroupKind.BodyPart);
			}
			else if (wanted.Equals("all", StringComparison.OrdinalIgnoreCase))
			{
				segmentationNotes.AddRange(split.Diagnostics);
				selected = split.Groups;
			}
			else
			{
				segmentationNotes.AddRange(split.Diagnostics);
				var names = wanted.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
					.ToHashSet(StringComparer.OrdinalIgnoreCase);
				selected = split.Groups.Where(group =>
					group.Kind == MeshGroupKind.BodyPart || names.Contains(group.Name));
			}

			var selectedGroups = selected.ToArray();

			var snapshot = await CliEquipmentFacts.LoadAsync(
				new StoragePaths(workspace.ManagerRoot ?? Directory.GetCurrentDirectory(), workspace.LibraryRoot), default).ConfigureAwait(false);
			var facts = CliEquipmentFacts.Project(snapshot, null, null);
			var (donorCandidates, missing) = CliSourceConvert.SelectDonors(facts.Kits);
			if (missing.Count != 0)
				throw new CliUserException("DonorMissing", $"游戏装备表里找不到这些部位的外壳 Unit：{string.Join("、", missing)}。");

			var (donors, donorFailures) = await CliSourceConvert.LoadDonorsAsync(gameData, donorCandidates, default).ConfigureAwait(false);
			if (donorFailures.Count != 0)
				throw new CliUserException("DonorUnusable", $"这些部位找不到可用的外壳 Unit（需要带槽位记录）：{string.Join("、", donorFailures)}。");

			var unitIdentities = ResolveUnitIdentities(invocation.Options);
			var plans = selectedGroups.SelectMany(group =>
			{
				var donor = donors[group.Region];
				var slotName = CliSourceConvert.SlotNames[group.Region];
				var pieceType = group.Kind == MeshGroupKind.BodyPart ? "Undergarment" : "Armor";
				var ids = LookupIdentities(unitIdentities, slotName);
				// 没给身份 = 自定义素体形态：一个部位一份 Unit。
				if (ids.Count == 0)
					return [new VpkUnitPlan(group, donor, slotName, pieceType)];
				// 给了身份 = 每个目标行各出一份（几何相同、身份不同）。
				return ids.Select(id => new VpkUnitPlan(group, donor, slotName, pieceType, id)).ToArray();
			}).ToArray();

			var headerTemplate = (await new HD2ModAdaptation.PatchReconstruction.GameDataPackageResolver(gameData)
				.GetPackageTocAsync(donorCandidates.Values.First()[0].ArchiveId).ConfigureAwait(false))?.Data;

			Directory.CreateDirectory(Path.GetFullPath(output));
			// 素体 Key 由调用方生成：它要同时出现在 Patch 的 Unit 归属与工作区的素体定义里。
			// 输出目录里已经有 `custom-model.json` 时**复用它**（model key + unit id 基）。
			//
			// 为什么：重跑同一个目录应当是**原地替换**，而不是新建一个模型。
			// 否则 unit id 会重新随机 —— 工作区里那些映射全部失效，得重新映射；
			// 而且工作区会多出一条重复的模型记录。
			//
			// unit id 的生成是 `seed + index`（index 从 1 起），所以最小那个 id 减 1 就是 seed。
			// 显式 `--reuse-model` 时改用调用方指定的那份（重构建就靠它把 id 接上）。
			string? reusedModelKey = null;
			ulong? reusedUnitIdSeed = null;
			var existingModelPath = ResolveReuseModelPath(invocation.Options, Path.GetFullPath(output));
			if (existingModelPath is not null)
			{
				using var existingDocument = System.Text.Json.JsonDocument.Parse(File.ReadAllText(existingModelPath));
				if (existingDocument.RootElement.TryGetProperty("key", out var existingKeyElement))
					reusedModelKey = existingKeyElement.GetString();
				if (existingDocument.RootElement.TryGetProperty("pieces", out var existingPiecesElement))
				{
					var smallest = ulong.MaxValue;
					foreach (var pieceElement in existingPiecesElement.EnumerateArray())
					{
						if (pieceElement.TryGetProperty("unit", out var unitElement)
							&& ulong.TryParse(unitElement.GetString(),
								System.Globalization.NumberStyles.HexNumber,
								System.Globalization.CultureInfo.InvariantCulture, out var existingUnitId)
							&& existingUnitId < smallest)
						{
							smallest = existingUnitId;
						}
					}

					if (smallest != ulong.MaxValue)
						reusedUnitIdSeed = (smallest - 1) & 0x7fffffffffff0000UL;
				}
			}

			var modelKey = reusedModelKey ?? "custom-" + Guid.NewGuid().ToString("N");
			var displayName = string.IsNullOrWhiteSpace(invocation.Options.Name)
				? Path.GetFileNameWithoutExtension(vpkPath)
				: invocation.Options.Name.Trim();
			// 材质来源是可选的：不给就只能沿用外壳护甲的材质（形状对、贴图是别人的）。
			// 给了就把每个 Unit 的每段都指向**自己新造的**材质，并把 Material + Texture
			// 写进**独立的材质包**（约定：一个 VPK 一个 patch，材质来自别的 VPK）。
			SourceMaterialConverter? materialConverter = null;
			if (!string.IsNullOrWhiteSpace(invocation.Options.MaterialSource))
			{
				var entries = invocation.Options.MaterialSource
					.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
					.ToArray();
				var directories = entries.Where(Directory.Exists).ToArray();
				var files = entries.Where(File.Exists).ToArray();
				var materialSource = directories.Length != 0
					? SourceMaterialSource.OpenDirectories(directories)
					: SourceMaterialSource.Open(files);
				if (materialSource.VmtCount == 0)
					throw new CliUserException("MaterialSourceEmpty",
						$"材质来源里一个 .vmt 都没有（扫了 {materialSource.VpkPaths.Count} 个包）。请确认 --material-source 指向 L4D2 游戏目录与 addons 目录。");
				var encoderPath = Bc7Encoder.Locate(Environment.GetEnvironmentVariable("HD2_TEXCONV"));
				// 材质模板已随程序集内置，不会缺；这里只挡 texconv。
				var templates = Hd2MaterialTemplateLibrary.Locate();
				if (encoderPath is null)
					throw new CliUserException("MaterialToolchainMissing",
						"缺少材质工具链："
						+ $"texconv 未找到（找过 {Bc7Encoder.DescribeSearchLocations()}）。"
						+ "这是发布包缺文件，不是这个包本身的问题。");
				var encoder = new Bc7Encoder(encoderPath);
				// matcap 平均色要按**三角形面积加权**算，所以需要几何——在这里一次算好，
				// 而不是让转换器按材质名去猜（它看不到整个模型的三角形）。
				// 只有真的命中 matcap 规则（tint ≥ 0.9）的材质才会被解码。
				var matcapMeans = SourceMaterialConverter.ComputeMatCapMeans(
					materialSource, inputs.Geometry, inputs.Model.MaterialPaths, encoder);
				// matcap / lightwarp 都需要**世界方向**的法线（理由见 UvNormalBake）。
				// 一次烘好按材质名索引，转换器那边按材质取用；烘不出来就是 null，不影响材质成败。
				// 懒烘焙 + 缓存：只有真的用到（有 matcap / lightwarp）的材质才会被烘，
				// 免得一次给几十个材质各留一张 UV 法线图（512² × 4 字节 = 1 MB/材质）。
				var indexOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
				for (var i = 0; i < inputs.Model.MaterialPaths.Count; i++)
					indexOf[Path.GetFileNameWithoutExtension(VmtDocument.NormalizePath(inputs.Model.MaterialPaths[i]))] = i;
				var uvNormalCache = new System.Collections.Concurrent.ConcurrentDictionary<string, UvNormalMap?>(StringComparer.OrdinalIgnoreCase);
				UvNormalMap? WorldNormal(string stem)
					=> uvNormalCache.GetOrAdd(stem, key => indexOf.TryGetValue(key, out var index)
						? UvNormalBake.Bake(inputs.Geometry, index)
						: null);
				materialConverter = new SourceMaterialConverter(materialSource, encoder, templates,
					// 压暗默认关闭：它改的是**观感**而不是正确性，不擅自打开。
					invocation.Options.AlbedoFactor is { } factor
						? new AlbedoAdjustment(AlbedoDarkenMode.Multiply, factor)
						: null,
					matcapMeans,
					idNamespace: ResolveIdNamespace(invocation.Options),
					cutoutStrategy: ResolveCutoutStrategy(invocation.Options),
					matcapBakeGain: invocation.Options.MatcapGain ?? 1.0,
					alphaExperiment: ResolveAlphaExperiment(invocation.Options),
					ditherScale: invocation.Options.DitherScale ?? 1,
					ditherDensity: invocation.Options.DitherDensity ?? 0.75,
					ditherPattern: ResolveDitherPattern(invocation.Options),
					metalRoughness: invocation.Options.MetalRoughness ?? MaterialAppearance.DefaultMetalRoughness,
					metalCutout: ResolveMetalCutout(invocation.Options),
					cutoutTemplate: ResolveCutoutTemplate(invocation.Options),
					normalFlipY: invocation.Options.NormalFlipY ?? false,
					noDrawPolicy: ResolveNoDrawPolicy(invocation.Options),
					worldNormalFactory: WorldNormal);
			}

			// **只测量、不动几何**：按每件自己的 UV 采一遍底色 alpha，把"裁下去会打穿"的件
			// 回传给材质层按不透明处理。必须在装配之前（材质就是在装配里造的）。
			//
			// 实测 MourningVeil（2026-11-14）：月牙挂饰 55%、挂钟耳坠 40% 的顶点落在 alpha≈0 的一侧 ——
			// 它们的 VMT 确实声明了 `$alphatest 1`，但底图是被十几个材质共用的装饰件图集，
			// 这份 alpha 用在这些件上就是错的。照裁 = 一片完整的件被打成筛子。
			if (materialConverter is not null)
			{
				// 先接模型包阶段留下的判据（材质 VPK 里没有几何，本地测不出来）。
				var handoff = Path.Combine(Path.GetFullPath(output), CutoutOpaqueFileName);
				if (File.Exists(handoff))
				{
					var handedOver = File.ReadAllLines(handoff)
						.Where(line => !string.IsNullOrWhiteSpace(line))
						.ToArray();
					if (handedOver.Length > 0)
					{
						materialConverter.AddOpaqueMaterials(handedOver);
						Console.Error.WriteLine(
							$"按模型阶段交下来的镂空判据，把 {handedOver.Length} 个材质改为不透明："
							+ string.Join(", ", handedOver));
					}
				}

				var measured = CutoutMesh.Measure(
					inputs.Geometry,
					inputs.Model.MaterialPaths,
					materialConverter.TryCreateAlphaSampler,
					inputs.Model.MaterialPaths.Select(CutoutMesh.StemOf).ToArray());

				// 2026-11-14：不再按统计量判定该不该镂空（见 CutoutMesh.Measure 的注释）。
				var holey = Array.Empty<CutoutMesh.MaterialAlpha>();
				foreach (var item in holey)
				{
					Console.Error.WriteLine(
						$"不镂空 {item.Material}：alpha 只有 {item.Inside * 100.0 / item.Total:F0}% 的顶点可见"
						+ $"（{item.Inside}/{item.Total}）—— 裁了会把件打穿，按不透明处理");
				}

				materialConverter.AddOpaqueMaterials(holey.Select(item => item.Material));
			}

			var package = await new VpkPatchAssembler().AssembleAsync(
				plans, retarget, inputs.Geometry, avatar, headerTemplate,
				Path.GetFullPath(output), "9ba626afa44a3aa3.patch_0", modelKey,
				cancellationToken: default,
				sourceMaterialNames: inputs.Model.MaterialPaths,
				materialConverter: materialConverter,
				unitIdSeed: reusedUnitIdSeed,
				eyeFrame: EyeFrame.FromBones(inputs.Model.Bones),
				noDrawPolicy: ResolveNoDrawPolicy(invocation.Options),
				idNamespace: ResolveIdNamespace(invocation.Options),
				mergeHeadIntoTorso: MergeHeadIntoArmour(invocation.Options)).ConfigureAwait(false);

			if (segmentationNotes.Count != 0)
				package = package with { Warnings = [.. package.Warnings, .. segmentationNotes] };

			// 登记素体。**只写工作区**（`<mod库>/.hd2modmanager/armor-registry.workspace.json`），
			// 由管理器自己把它编译成 `armor-registry.protocol`——直接改协议文件会被下一次应用覆盖。
			string? registryError = null;
			if (package.IsValid && workspace.ManagerRoot is not null && workspace.LibraryRoot is not null)
			{
				try
				{
					var registry = new RuntimeArmorRegistryService(
						new StoragePaths(workspace.ManagerRoot, workspace.LibraryRoot),
						invocation.Options.RegistryRoot);
					// ⚠️ **先读工作区，再决定名字。** 用户可能在护甲映射页里给这具素体改过名，
					// 那是他唯一的可编辑处；重跑转换（导入 / 重构建）若把名字盖回 VPK 文件名，
					// 表现就是"改名过一会又被还原"。见 ResolveRegisteredModelName。
					var latest = await registry.ReadSnapshotAsync(default).ConfigureAwait(false);
					var existingDefinitions = latest.Document.ModelDefinitions;
					var registeredName = ResolveRegisteredModelName(displayName, existingDefinitions, modelKey);
					var model = new RuntimeArmorRegistryModel(
						modelKey,
						null,
						package.Units.Where(unit => unit.IsValid)
							.SelectMany(unit => unit.RegistryPieces.Select(piece =>
								new RuntimeArmorRegistryModelPiece(
									piece.Body, unit.UnitId, piece.Slot, piece.PieceType, IsDefaultBase: piece.IsDefaultBase)
									{ MovedFrom = piece.MovedFrom }))
							.ToArray(),
						registeredName);
					// 写进 Mod 目录的那份也必须带上这个名字：它是"这具素体属于哪个 Mod"的凭证，
					// 重构建会拿它当输入（`--reuse-model`），名字漂了就会在下一轮又变回去。
					await File.WriteAllTextAsync(
						Path.Combine(Path.GetFullPath(output), "custom-model.json"),
						JsonSerializer.Serialize(model, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }))
						.ConfigureAwait(false);
					// 同 key 已存在就**替换**，否则追加。
					// 追加会让"重跑同一个目录"在工作区里堆出重复的模型记录。
					var replaced = false;
					var merged = new RuntimeArmorRegistryModel[existingDefinitions.Count];
					for (var i = 0; i < existingDefinitions.Count; i++)
					{
						if (string.Equals(existingDefinitions[i].Key, model.Key, StringComparison.Ordinal))
						{
							merged[i] = model;
							replaced = true;
						}
						else
						{
							merged[i] = existingDefinitions[i];
						}
					}

					await registry.SaveWorkspaceAsync(
						latest.Document with
						{
							ModelDefinitions = replaced ? merged : [.. existingDefinitions, model],
						},
						default).ConfigureAwait(false);
				}
				catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
				{
					registryError = exception.Message;
				}
			}
			else if (package.IsValid)
			{
				registryError = "缺少 --manager-root 或 --library，无法写入素体工作区。";
			}

			var summary = new
			{
				ok = package.IsValid && registryError is null,
				vpk = Path.GetFullPath(vpkPath),
				mdl = inputs.MdlPath,
				output = Path.GetFullPath(output),
				modelKey,
				modelName = displayName,
				groups = split.Groups.Count,
				selected = selectedGroups.Length,
				units = package.Units,
				donors = donors.ToDictionary(pair => pair.Key.Name(), pair => new
				{
					archive = pair.Value.ArchiveName,
					unit = $"0x{pair.Value.FileId:x16}",
					slot = pair.Value.Model.CustomizationInfo.Slot,
				}),
				diagnostics = package.Diagnostics,
				materialPack = package.MaterialPackPath is null ? null : Path.GetFileName(package.MaterialPackPath),
				materialCount = package.MaterialCount,
				textureCount = package.TextureCount,
				// 源材质 → HD2 材质 id 的对照表。诊断"某部位贴图不对"时按它定位：
				// 材质 id 是从 $basetexture 哈希出来的，看 id 认不出是谁。
				// `mergedInto` 非 null 表示这个源材质被并进了那个源序号的材质
				// ——**必须报出来**，否则发光变体这类"安静丢掉一层"的情况永远发现不了。
				materials = package.Materials.Select(item => new
				{
					index = item.SourceMaterialIndex,
					source = item.SourceMaterialName,
					baseTexture = item.BaseTexture,
					material = $"0x{item.MaterialId:x16}",
					template = item.TemplateName,
					mergedInto = item.MergedIntoSourceIndex,
				}),
				mergedMaterialCount = package.Materials.Count(item => item.MergedIntoSourceIndex is not null),
				registryError,
			};
			Emit(invocation.Options, summary, () => CliSourceConvert.Format(
				inputs.MdlPath, Path.GetFullPath(output), split.Groups.Count, selectedGroups.Length,
				package, modelKey, displayName, registryError));
			return summary.ok ? 0 : 2;
		}

		if (command.Length is 3 or 4 && command[0] == "source" && command[1] == "retarget")
		{
			// M1 验收工具：把 VPK + HD2 骨架跑一遍重定向，把顶点位置写成 npz，供与 Python 实验线逐点对拍。
			// 它刻意不写任何 Patch：M1 只验证数学，落包是 M2 之后的事。
			var vpkPath = invocation.Command[2];
			if (!File.Exists(vpkPath))
				throw new CliUserException("VpkNotFound", $"找不到 VPK 文件：{vpkPath}");
			if (string.IsNullOrWhiteSpace(invocation.Options.AvatarToc) || !File.Exists(invocation.Options.AvatarToc))
				throw new CliUserException("AvatarTocRequired", "请用 --avatar-toc 指定 HD2 avatar Unit 的 TocData 文件。");
			var output = RequireOutput(invocation.Options, "source retarget");
			var stem = command.Length == 4 ? invocation.Command[3] : null;

			var inputs = SourceRetargetPipeline.LoadSource(vpkPath, stem);
			var rig = SourceRetargetPipeline.LoadRig(invocation.Options.AvatarToc, invocation.Options.BoneHash);
			var result = SourceRetargetPipeline.Run(inputs, rig);

			var arrays = new Dictionary<string, Array>(StringComparer.Ordinal)
			{
				["ours_bind"] = RetargetResult.ToArray(result.Output),
				["ours_game"] = RetargetResult.ToArray(result.IdleOutput),
				["src_tpose"] = RetargetResult.ToArray(result.SourcePoints),
				["snapped"] = RetargetResult.ToArray(result.Aligned),
			};
			NpzFile.Write(Path.Combine(output, "model.npz"), arrays);
			var summary = CliSourceRetarget.Project(inputs, rig, result) with
			{
				OutputDirectory = Path.GetFullPath(output),
			};
			Emit(invocation.Options, new { ok = true, retarget = summary }, () => CliSourceRetarget.Format(summary));
			return 0;
		}

		throw new CliUserException("UnknownCommand", BuildUnknownCommandMessage(invocation.Command));
	}

	/// <summary>顶层命令名。只用于"未知命令给建议"，不参与派发——派发仍以代码顺序为准。</summary>
	private static readonly string[] KnownCommands =
	[
		"agent", "armor-registry", "assets", "capabilities", "context", "custom-model", "deploy", "doctor",
		"equipment", "game", "gamedata", "help", "import", "library", "mod", "option", "patch", "physbone",
		"profile", "repair", "settings", "source", "status", "unit", "version", "vpk", "vpk2patch", "wardrobe",
	];

	/// <summary>
	/// 未知命令时给出最接近的那个。
	/// <para>
	/// <b>为什么要做。</b>一句"不支持的命令"把「我拼错了」和「这个功能不存在」混成一件事。
	/// 实测代价：<c>hd2mod source convert</c>（少参数）曾经退化成 UnknownCommand，使用者于是
	/// 以为整条命令不存在。相似的输入形状应当命中"最接近的命令"，而不是让人自己去翻帮助。
	/// </para>
	/// </summary>
	private static string BuildUnknownCommandMessage(IReadOnlyList<string> command)
	{
		var entered = command.Count == 0 ? string.Empty : command[0];
		var closest = KnownCommands
			.Select(name => (Name: name, Distance: Distance(entered, name)))
			.OrderBy(item => item.Distance)
			.ThenBy(item => item.Name, StringComparer.Ordinal)
			.FirstOrDefault();
		var hint = closest.Name is not null && closest.Distance <= 3
			? $"最接近的是 '{closest.Name}'：hd2mod {closest.Name} …。"
			: "运行 hd2mod help 看全部命令；机器可读清单用 hd2mod capabilities --json。";
		return $"不支持的命令：{string.Join(' ', command)}。{hint}";
	}

	/// <summary>Levenshtein 距离。只给建议用，不做性能优化。</summary>
	private static int Distance(string left, string right)
	{
		var previous = new int[right.Length + 1];
		var current = new int[right.Length + 1];
		for (var j = 0; j <= right.Length; j++) previous[j] = j;
		for (var i = 1; i <= left.Length; i++)
		{
			current[0] = i;
			for (var j = 1; j <= right.Length; j++)
			{
				var cost = char.ToLowerInvariant(left[i - 1]) == char.ToLowerInvariant(right[j - 1]) ? 0 : 1;
				current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
			}
			(previous, current) = (current, previous);
		}
		return previous[right.Length];
	}

	/// <summary>
	/// 护甲存档的 hex。**所有 patch 都必须挂在这个存档下**——Unit 与材质是注入护甲套件的，
	/// 换个存档 hex 就落不到同一组里，游戏不会把它们当成一件护甲。
	/// </summary>
	private const string ArmorArchiveHex = "9ba626afa44a3aa3";

	/// <summary>
	/// 模型包阶段算出的"裁了会打穿 ⇒ 按不透明处理"的材质清单文件名。
	/// <para>
	/// 落盘在共用的 <c>--output</c> 目录：<c>mod rebuild</c> 顺序转换模型 VPK 与材质 VPK，
	/// 两者拿到的是同一个输出目录，所以这是天然的交接点 —— 材质 VPK 里没有 .mdl/.vvd/.vtx，
	/// 那条链上 `inputs.Geometry` 是空的，本地测不出这份判据。
	/// </para>
	/// </summary>
	private const string CutoutOpaqueFileName = "cutout-opaque.txt";

	/// <summary>一次"VPK → patch"的产出。`vpk2patch` 队列里每项对应一个。</summary>
	private sealed record VpkConversionOutcome(
		string VpkPath,
		string Kind,
		string OutputDirectory,
		string? MdlPath,
		int GroupCount,
		int SelectedCount,
		VpkPackageResult Package,
		string ModelKey,
		string ModelName,
		IReadOnlyDictionary<BodyRegion, UnitDonor> Donors,
		string? RegistryError)
	{
		/// <summary>
		/// 这个模型<b>自带的 <c>$BodyGroup</c> 变体</b>翻译出来的开关定义（名字 = 作者的 bodypart 名）。
		/// <para>
		/// 和 `XXX关.vpk` 那些开关包是同一类东西的两种来源：包提供 `$no_draw` 覆盖，bodygroup 写在
		/// mdl 自己里面。两者按材质掩码去重（见 <c>CliSectionGroupResolver</c>）。
		/// </para>
		/// <para>
		/// 它们不需要任何外部文件跟着 Mod 走 —— 模型 VPK 就在 Mod 根里，重建时永远能重新推导。
		/// </para>
		/// </summary>
		public IReadOnlyList<CliSectionGroupResolver.ComponentSwitchDefinition> BodyGroupSwitches { get; init; } = [];
	}

	/// <summary>
	/// 这次 <c>vpk rekey</c> 要不要做**头身合并**。只有显式传 <c>--head-merge on</c> 才做。
	/// <para>
	/// <b>默认关</b>：合并改变的是"头画在哪"——把我们模型的头搬进护甲套件的胸部槽位，
	/// 并让那件头盔 item 变成空模型。这种事必须由用户明确选择，不该成为默认行为。
	/// 管理器侧有「头身合并到身体」开关，用户打开它才会传 <c>on</c>。
	/// </para>
	/// </summary>
	/// <summary>
	/// 头身合并是**实验 / 不安全**功能，必须由用户明确同意。
	/// <para>
	/// 这里把"先问用户"变成硬约束：`--head-merge on` 不带 `--head-merge-consent` 直接拒绝。
	/// 不这么做，agent 会替用户默认同意——而这件事改的是"头画在哪一件装备上"，
	/// 出了问题是用户自己的 Mod 承担后果。
	/// </para>
	/// </summary>
	private static void EnsureHeadMergeConsent(CliGlobalOptions options)
	{
		if (!MergeHeadIntoArmour(options) || options.HeadMergeConsent)
			return;
		throw new CliUserException("HeadMergeConsentRequired",
			"--head-merge on 是实验 / 不安全功能（它改变头画在哪一件装备上，还会让那件头盔 item 变成空模型）。"
			+ "调用方（尤其是 agent）必须先向用户说明这一点并取得明确同意；"
			+ "用户同意后，在命令里加上 --head-merge-consent 再重试。");
	}

	private static bool MergeHeadIntoArmour(CliGlobalOptions options)
		=> string.Equals(options.HeadMerge, "on", StringComparison.OrdinalIgnoreCase);

	/// <summary>
	/// 解析 <c>--disabled "unit:1,2;unit:3"</c>（<c>vpk rekey</c> 用）。
	/// <para>
	/// 键是<b>来源</b> Unit 键——管理器存的状态就是按来源 patch 记的。写成这种扁平格式而不是
	/// JSON：它是命令行参数，可读、可手写、可贴进 issue；而 JSON 在这里只会多一层转义。
	/// </para>
	/// </summary>
	private static IReadOnlyDictionary<string, IReadOnlyCollection<int>>? ParseDisabledSections(string? raw)
	{
		if (string.IsNullOrWhiteSpace(raw))
			return null;
		var result = new Dictionary<string, IReadOnlyCollection<int>>(StringComparer.OrdinalIgnoreCase);
		foreach (var entry in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			var colon = entry.IndexOf(':');
			if (colon <= 0)
				throw new CliUserException("DisabledSectionsInvalid",
					$"--disabled 的每一项都要写成 unit:1,2，实际是 '{entry}'。");
			var unit = entry[..colon].Trim();
			if (unit.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
				unit = unit[2..];
			var sections = entry[(colon + 1)..]
				.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				.Select(text => int.TryParse(text, out var index) && index >= 0
					? index
					: throw new CliUserException("DisabledSectionsInvalid",
						$"--disabled 里的 section 下标必须是非负整数，实际是 '{text}'。"))
				.Order()
				.ToArray();
			if (sections.Length != 0)
				result[unit] = sections;
		}

		return result.Count == 0 ? null : result;
	}
	/// <summary>
	/// 往 stderr 打一行<b>机器可读</b>的进度。管理器按行解析它来驱动任务条。
	/// <para>
	/// <b>为什么走 stderr 而不是 stdout。</b>stdout 是结论（<c>--json</c> 时是那一整份报告），
	/// 中间混进进度行会让它不再是合法 JSON。stderr 本来就是"人看的话"，加一行带固定前缀的
	/// 结构化行不影响任何现有调用方——不解析它的调用方会把它当普通提示打印出来。
	/// </para>
	/// <para>
	/// 格式固定四个字段：<c>#progress &lt;阶段键&gt; &lt;已完成&gt; &lt;总数&gt; &lt;文案&gt;</c>。
	/// 阶段键是稳定的英文标识（<c>queue</c> / <c>materials</c> / <c>textures</c> / <c>units</c>），
	/// 文案是给人看的中文——管理器只按阶段键决定怎么把两个计数合成一个百分比。
	/// </para>
	/// </summary>
	private static void Progress(string phase, int done, int total, string text)
		=> Console.Error.WriteLine(HD2ModCore.Infrastructure.VpkProgressLine.Format(phase, done, total, text));

	/// <summary>
	/// 把一个转换失败翻译成"能定位"的一句话。
	/// <para>
	/// <b>为什么不能直接写 <c>exception.Message</c>。</b>装配器里的材质转换跑在
	/// <c>Parallel.For</c> 里，那里抛出来的任何异常都会被包成 <see cref="AggregateException"/>，
	/// 于是用户看到的是一句
	/// <c>One or more errors occurred. (Arithmetic operation resulted in an overflow.)</c>
	/// —— 既没有类型、也没有位置，连"是哪个阶段"都看不出来（实测 2026-11-04 的
	/// `牛牛rebone替换路易斯.vpk`，整批只报"转换 0 个"）。
	/// </para>
	/// <para>
	/// 这里把聚合异常摊平，取**去重后的前几条**内层消息，并附上第一条的
	/// 「异常类型 @ 方法名」，让报告本身就能指出嫌疑点。
	/// </para>
	/// </summary>
	internal static string DescribeFailure(Exception exception)
	{
		ArgumentNullException.ThrowIfNull(exception);
		if (exception is not AggregateException aggregate)
			return $"{exception.GetType().Name}：{exception.Message}{FirstFrame(exception)}";

		var inner = aggregate.Flatten().InnerExceptions;
		if (inner.Count == 0) return aggregate.Message;
		var messages = inner
			.Select(item => $"{item.GetType().Name}：{item.Message}")
			.Distinct(StringComparer.Ordinal)
			.Take(3)
			.ToArray();
		var summary = inner.Count == 1 ? messages[0] : $"{inner.Count} 处失败 —— " + string.Join("；", messages);
		return summary + FirstFrame(inner[0]);
	}

	/// <summary>第一个"有名字"的栈帧（形如 <c> @ SourceMaterialConverter.BuildOpacityMask</c>）。</summary>
	private static string FirstFrame(Exception exception)
	{
		var frames = new System.Diagnostics.StackTrace(exception, fNeedFileInfo: false).GetFrames();
		foreach (var frame in frames ?? [])
		{
			var method = frame.GetMethod();
			if (method?.DeclaringType is not { } declaring) continue;
			// 跳过本方法自己与聚合包装，留下真正出事的那一层。
			if (method.Name is "DescribeFailure" or "FirstFrame" or "Invoke" or "MoveNext") continue;
			return $" @ {declaring.Name}.{method.Name}";
		}

		return string.Empty;
	}

	/// <summary>
	/// 装配器的进度回调：把内部阶段键翻成给人看的文案。
	/// <para>回调在工作线程上，<see cref="Console.Error"/> 自带同步，所以直接写就行。</para>
	/// </summary>
	private static void ReportAssembleProgress(string phase, int done, int total)
	{
		var label = phase switch
		{
			"materials" => "材质",
			"textures" => "贴图",
			"units" => "Unit",
			_ => phase,
		};
		Progress(phase, done, total, $"{label} {done}/{total}");
	}
	/// <summary>
	/// <c>--id-namespace</c> 的值是<b>来源标识</b>（通常就是来源压缩包/目录名），不是 token 本身。
	/// <para>
	/// <b>为什么在 CLI 里派生而不是让调用方传 token。</b>派生规则只该有一份：管理器、命令行、
	/// 将来别的入口都传"名字"，token 由 <see cref="Hd2AssetId.NamespaceFor"/> 统一算。
	/// 让调用方自己算，两边一旦漂移就是"同一份包重转得到两套 id"——那种问题查起来极贵。
	/// </para>
	/// <para>不传 = <c>null</c> = 旧行为（id 只由名字决定，与历史产物逐位相同）。</para>
	/// <para>
	/// <c>--id-namespace-token</c> 直接给 token，跳过派生。它只为"只重转一批里的某一个包"
	/// 存在：那时手上没有原压缩包名，而模型 patch 里引用的材质 id 是按那个 token 算的。
	/// </para>
	/// </summary>
	/// <summary>
	/// 读 <c>--unit-ids</c> 的 JSON：把"部位槽位名"映射到"目标护甲那一行的 Unit 身份"。
	/// <para>
	/// 形状（键 = <c>sections.json</c> 里的 slot 名，四个字符串是目标 Unit TocData 里的原样值）：
	/// <code>
	/// {
	///   "Torso": { "unit": "cae35ee15168145f",
	///              "bodyType": "HelldiverCustomizationBodyType_Slim",
	///              "slot": "HelldiverCustomizationSlot_Torso",
	///              "pieceType": "HelldiverCustomizationPieceType_Undergarment",
	///              "weight": "HelldiverCustomizationWeight_Medium" }
	/// }
	/// </code>
	/// </para>
	/// <para>
	/// <b>为什么要外部喂而不是从目标护甲自动推。</b>转换器手里只有游戏数据包，没有
	/// "用户选了哪件护甲"这件事；而查那件事要装备表（管理器侧）。把身份表当成一份
	/// 显式输入，转换器就仍然只做"照单生产"，出问题只需看这一份表。
	/// </para>
	/// </summary>
	private static IReadOnlyDictionary<string, IReadOnlyList<VpkUnitIdentityOverride>>? ResolveUnitIdentities(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.UnitIds))
			return null;
		var path = Path.GetFullPath(options.UnitIds);
		if (!File.Exists(path))
			throw new CliUserException("UnitIdsFileMissing", $"--unit-ids 指向的文件不存在：{path}");
		var document = System.Text.Json.JsonSerializer.Deserialize<
			Dictionary<string, System.Text.Json.JsonElement>>(File.ReadAllText(path))
			?? throw new CliUserException("UnitIdsInvalid", $"--unit-ids 不是合法的 JSON 对象：{path}");

		// 一个部位可以有**多个**身份：HD2 的原生护甲按体型分行存 Unit（Slim / Stocky 各一个），
		// 而我们一个部位只有一份几何。所以这里允许给一串身份，转换器会为每个身份各出一份 Unit，
		// 几何相同、身份不同——不这样的话，玩家是另一种体型就会看到原版内衣。
		var result = new Dictionary<string, IReadOnlyList<VpkUnitIdentityOverride>>(StringComparer.OrdinalIgnoreCase);
		foreach (var (slotName, element) in document)
		{
			var items = element.ValueKind == System.Text.Json.JsonValueKind.Array
				? element.EnumerateArray().ToArray()
				: [element];
			var identities = new List<VpkUnitIdentityOverride>(items.Length);
			foreach (var item in items)
			{
				string? Read(string name)
					=> item.ValueKind == System.Text.Json.JsonValueKind.Object
						&& item.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
							? value.GetString()
							: null;
				var unit = Read("unit");
				if (string.IsNullOrWhiteSpace(unit))
					throw new CliUserException("UnitIdsInvalid", $"--unit-ids 里 '{slotName}' 有一项缺 unit。");
				identities.Add(new VpkUnitIdentityOverride(
					unit!.Trim().ToLowerInvariant(),
					Read("bodyType") ?? "HelldiverCustomizationBodyType_Any",
					Read("slot") ?? $"HelldiverCustomizationSlot_{slotName}",
					Read("pieceType") ?? "HelldiverCustomizationPieceType_Undergarment",
					Read("weight") ?? "HelldiverCustomizationWeight_Medium"));
			}

			result[slotName] = identities;
		}

		return result.Count == 0 ? null : result;
	}

	/// <summary>按槽位名取身份列表；容忍 Hip/Hips 这类写法差异。</summary>
	private static IReadOnlyList<VpkUnitIdentityOverride> LookupIdentities(
		IReadOnlyDictionary<string, IReadOnlyList<VpkUnitIdentityOverride>>? identities, string slotName)
	{
		if (identities is null)
			return [];
		if (identities.TryGetValue(slotName, out var exact))
			return exact;
		foreach (var candidate in new[] { slotName + "s", slotName.TrimEnd('s'), slotName.Replace("Hip", "Hips") })
			if (identities.TryGetValue(candidate, out var loose))
				return loose;
		return [];
	}

	private static string? ResolveIdNamespace(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.IdNamespaceToken))
			return options.IdNamespaceToken.Trim();
		return string.IsNullOrWhiteSpace(options.IdNamespace) ? null : Hd2AssetId.NamespaceFor(options.IdNamespace);
	}

	/// <summary>
	/// <c>--cutout</c> 的三个档位（见 <see cref="CutoutStrategy"/>）。不给 = A 档 = 历史行为。
	/// <para>
	/// 存在这个开关的唯一理由是<b>实机 A/B/C 对照</b>：三档分别对应三种关于"HD2 怎么镂空"的假设，
	/// 谁也说服不了谁，只能进游戏看。定下来之后产品侧应当只留一档，这个开关就退化成诊断用。
	/// </para>
	/// </summary>
	/// <summary>
	/// 半透明实验开关（--alpha-experiment）。不传 = 现有行为。
	/// </summary>
	/// <summary>
	/// "既要镂空又是金属"时的取舍（--metal-cutout）。不传 = 保镂空（历史行为）。
	/// <para>
	/// HD2 的 <c>advanced</c> 有金属度没镂空、<c>alphaclip</c> 有镂空没金属度，
	/// 这两个属性<b>无法共存</b>——实机已验证（docs/vpk-cutout-strategies-20261101.md §5）。
	/// </para>
	/// </summary>
	/// <summary>
	/// 镂空件用哪个模板（--cutout-template）。不传 = alphaclip（历史行为）。
	/// <para>
	/// <c>alphaclip</c> 只有 3 个槽、<b>一个天气/雪槽都没有</b>（雪地会被雪图层整个盖住）；
	/// <c>original</c> 是本体角色材质那套 13 槽，有 <c>WeatheringSpecial</c> 掩码和
	/// <c>SubsurfaceOpacity</c>，但同样没有金属度。详见
	/// docs/vpk-cutout-strategies-20261101.md §6。
	/// </para>
	/// </summary>
	private static CutoutTemplate ResolveCutoutTemplate(CliGlobalOptions options)
		// 环境变量兜底：管理器导入时没有这个开关的位置，而"镂空件到底走哪个模板"
		// 只能实机 A/B 定（alphaclip 有"军械库里不可见"的已知问题）。
		=> (options.CutoutTemplate ?? Environment.GetEnvironmentVariable("HD2_CUTOUT_TEMPLATE"))
			?.Trim().ToLowerInvariant() switch
		{
			"original" => CutoutTemplate.Original,

			_ => CutoutTemplate.AlphaClip,
		};

	private static MetalCutoutPolicy ResolveMetalCutout(CliGlobalOptions options)
		=> options.MetalCutout?.Trim().ToLowerInvariant() switch
		{
			"metal" => MetalCutoutPolicy.MetalWins,
			_ => MetalCutoutPolicy.CutoutWins,
		};

	/// <summary>
	/// 源侧 <c>$no_draw</c> 怎么落地（<c>--no-draw show|hide|drop</c>，<b>默认 <c>show</c></b>）。
	/// <para>
	/// <c>show</c>（默认）：照常显示。源侧的 <c>$no_draw</c> 只是材质层开关，网格仍在文件里——
	/// 移植过来之后"要不要看"交给 section 组件编辑器，那是可逆的；导入时替用户藏掉则不可逆。
	/// </para>
	/// <para>
	/// <c>hide</c>：几何保留、材质做成不显示（画面与 L4D2 一致，数据不丢）；
	/// <c>drop</c>：连几何一起丢（历史行为，不可恢复）。
	/// </para>
	/// <para>
	/// 没给命令行参数时读环境变量 <c>HD2_NO_DRAW</c>：管理器调用 CLI 时没有这个开关的位置。
	/// </para>
	/// </summary>
	/// <summary>
	/// `--cutout-geometry "mat_metal,mat_accmetal_tiara"`（或环境变量 `HD2_CUTOUT_GEOMETRY`）：
	/// 这批材质的「镂空」会被裁成**几何**（见 <c>CutoutMesh</c>），于是材质可以走 `advanced`、
	/// 拿到真正的金属度 —— 这是 HD2 里「镂空 + 金属」唯一能同时满足的路。
	/// <para>
	/// <b>空 = 完全不做</b>，行为与以前逐字节一致。这一点是刻意的：改动只该命中明确点名的材质，
	/// 绝不悄悄影响别的模型（教训：11-05 那几轮"全局改采样口径"把皮肤烘成了白/红）。
	/// </para>
	/// </summary>
	private static IReadOnlyCollection<string> ResolveCutoutGeometryMaterials(CliGlobalOptions options)
	{
		var raw = options.CutoutGeometry;
		if (string.IsNullOrWhiteSpace(raw))
			raw = Environment.GetEnvironmentVariable("HD2_CUTOUT_GEOMETRY");
		if (string.IsNullOrWhiteSpace(raw))
			return [];

		return raw
			.Split(new[] { ',', ';', ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.ToArray();
	}

	private static NoDrawPolicy ResolveNoDrawPolicy(CliGlobalOptions options)
		=> (options.NoDraw ?? Environment.GetEnvironmentVariable("HD2_NO_DRAW"))?.Trim().ToLowerInvariant() switch
		{
			"hide" => NoDrawPolicy.Hide,
			"drop" => NoDrawPolicy.Drop,
			_ => NoDrawPolicy.Show,
		};

	/// <summary>
	/// 抖动阈值图案（--dither-pattern）。不传 = 交错梯度噪声（无可见结构）。
	/// </summary>
	private static DitherPattern ResolveDitherPattern(CliGlobalOptions options)
		=> options.DitherPattern?.Trim().ToLowerInvariant() switch
		{
			"bayer" => DitherPattern.Bayer,
			_ => DitherPattern.InterleavedGradient,
		};

	/// <summary>
	/// 半透明实验开关（--alpha-experiment）。不传 = 现有行为。
	/// </summary>
	private static AlphaExperiment ResolveAlphaExperiment(CliGlobalOptions options)
		=> options.AlphaExperiment?.Trim().ToLowerInvariant() switch
		{
			"translucent" => AlphaExperiment.Translucent,
			"advanced-opacity" => AlphaExperiment.AdvancedOpacity,
			_ => AlphaExperiment.None,
		};

	/// <summary>
	/// `--cutout` 的三档位（见 <see cref="CutoutStrategy"/>）。不给 = A 档 = 历史行为。
	/// </summary>
	private static CutoutStrategy ResolveCutoutStrategy(CliGlobalOptions options)
		=> options.Cutout?.ToLowerInvariant() switch
		{
			"b" or "tuned" => CutoutStrategy.AlphaClipTuned,
			// 抖动透明：把渐变 alpha 抖成二值，用"点阵密度"近似半透明
			// （源侧 $allowalphatocoverage 的等价做法，见 CutoutStrategy.AlphaClipDithered）。
			"dither" => CutoutStrategy.AlphaClipDithered,
			"dither-strong" => CutoutStrategy.AlphaClipDitheredStrong,
			"rgb-inv" => CutoutStrategy.MaskInverted,
			"alpha" => CutoutStrategy.MaskInAlpha,
			"alpha-inv" => CutoutStrategy.MaskInAlphaInverted,
			_ => CutoutStrategy.AlphaClip,
		};

	/// <summary>
	/// 这次转换要**沿用**哪一份 <c>custom-model.json</c>（素体 key + unit id 基），没有就返回 <c>null</c>。
	/// <para>
	/// 两条来源，优先级明确：
	/// </para>
	/// <list type="number">
	/// <item><c>--reuse-model</c> 显式给的那份 —— 重构建用它。重构建必须转到临时目录里转换
	/// （校验通过才换进 <c>vpk2patch/</c>），临时目录当然是空的，不指过来 id 就会重新随机，
	/// 而 wardrobe 的开关掩码、真映射写进 dl_bin 的件表都按旧 id 记着，全部失效。</item>
	/// <item>输出目录里已有的那份 —— "重跑同一个目录"的原地替换，历史行为。
	/// 少了它，同一份 VPK 转两次就是两具互不相干的素体。</item>
	/// </list>
	/// </summary>
	private static string? ResolveReuseModelPath(CliGlobalOptions options, string outputDirectory)
	{
		if (!string.IsNullOrWhiteSpace(options.ReuseModel))
		{
			var explicitPath = Path.GetFullPath(options.ReuseModel);
			if (!File.Exists(explicitPath))
			{
				// 最常见的误用：把**模型 key**（`custom-…`）当成路径传进来。原始报错只会说
				// "文件不存在"，于是人会去查路径拼写，而真正的问题是参数种类给错了。
				var looksLikeKey = options.ReuseModel.StartsWith("custom-", StringComparison.OrdinalIgnoreCase)
					|| options.ReuseModel.Contains(Path.DirectorySeparatorChar) == false
						&& options.ReuseModel.Contains(Path.AltDirectorySeparatorChar) == false;
				throw new CliUserException("ReuseModelNotFound",
					$"--reuse-model 要的是**文件路径**，收到的是 '{options.ReuseModel}'（解析为 {explicitPath}，不存在）。"
					+ (looksLikeKey
						? "它长得像素体 key（custom-…）：请改成 `<这个 Mod 的 vpk2patch 目录>/custom-model.json` 的绝对路径。"
						: "它应当是上一次产物的 custom-model.json（在 vpk2patch/ 里）。"));
			}

			return explicitPath;
		}

		var existing = Path.Combine(outputDirectory, "custom-model.json");
		return File.Exists(existing) ? existing : null;
	}

	/// <summary>
	/// 登记素体时决定它的显示名：<b>工作区里已有的名字优先</b>。
	/// <para>
	/// <b>为什么不能用"这次转换的名字"覆盖。</b>护甲映射页允许用户给素体改名，那是他唯一的
	/// 可编辑处；而重跑转换（重新导入同一个包、重构建产物）时拿到的名字只是 VPK 文件名。
	/// 一次覆盖就等于把用户的修改抹掉 —— 实测症状是"改名过一会又被还原"，
	/// 因为重构建在后台随时可能发生，用户看不出是谁把它改回去的。
	/// </para>
	/// <para>
	/// 反过来，首次登记时工作区里还没有这条记录，于是照常用转换名 —— 语义正确。
	/// </para>
	/// </summary>
	internal static string ResolveRegisteredModelName(
		string incomingName,
		IReadOnlyList<RuntimeArmorRegistryModel> existing,
		string modelKey)
	{
		var current = existing.FirstOrDefault(model =>
			string.Equals(model.Key, modelKey, StringComparison.Ordinal));
		return string.IsNullOrWhiteSpace(current?.Name) ? incomingName : current!.Name!;
	}

	/// <summary>
	/// 这个材质 VPK 要出几套材质预设 —— 判据来自**队列里那个模型**的 skin family 表。
	/// <para>
	/// <b>为什么必须借模型。</b>材质包里没有 <c>.mdl</c>，而"这个包有几套配色"的答案写在模型的
	/// <c>numskinfamilies</c> / <c>skinindex</c> 里。管理器按「模型主体 + 它的材质包」分组转换，
	/// 所以队列里正好有一个模型（见 <c>VpkImportPlanner.BuildModelGroups</c>）。
	/// </para>
	/// <para>
	/// 拿不到模型时返回 <c>null</c> ⇒ 退回"一个 VPK 一个材质 patch"（老行为）。
	/// 那是**正确**的降级而不是妥协：没有族表就没有依据说这个包有几套。
	/// </para>
	/// </summary>
	private static IReadOnlyList<MaterialPreset>? ResolveMaterialPresets(
		RetargetInputs? model,
		SourceMaterialSource materialSource)
	{
		if (model is null || model.Model.MaterialPaths.Count == 0)
			return null;

		// 只处理**几何真正用到**的槽位：实测樱羽艾玛 40 个槽里只用前 17 个，
		// 表尾那 23 个是作者把变体材质当填充项列进去的产物。不筛掉的话每套预设都白背它们。
		var usedSlots = model.Geometry.Triangles
			.Select(triangle => triangle.MaterialIndex)
			.Where(index => index >= 0)
			.Distinct()
			.ToArray();
		if (usedSlots.Length == 0)
			return null;

		var presets = MaterialPresetPlan.Describe(
			model.Model,
			usedSlots,
			// 预设名从包内目录派生（实测 → blue / white / orange）。查不到就交给"预设 N"。
			name => materialSource.TryGetVmtSource(name, out _, out var entryPath) ? entryPath : null);

		return presets.Count > 1 ? presets : null;
	}

	/// <summary>
	/// 把一个 VPK 忠实地翻译成一个 patch。
	/// <para>
	/// <b>输出范围由 <paramref name="scopedMaterials"/> 决定</b>：给了就只写<b>这个 VPK 自己的</b>
	/// 材质与贴图（`vpk2patch` 的语义），不给就把用到的材质全部合并进一个材质包
	/// （`source convert` 的旧语义）。
	/// </para>
	/// <para>
	/// <b>为什么材质 VPK 也要整批的 <paramref name="materialBatch"/></b>：A1 的 <c>white.vmt</c>
	/// 指向的 <c>white.vtf</c> 只存在于 D1。自身优先、整批兜底，两条都不冲突：
	/// 兜底只影响"能不能读到"，不影响"写不写进本 patch"（那由 scope 决定）。
	/// </para>
	/// </summary>
	/// <param name="matcapModel">
	/// 队列里那个模型 VPK 的几何。材质 VPK 自己没有任何三角形，而 matcap 的平均色要按面积加权算，
	/// 所以它从队列里借。给 <c>null</c> 就不烘 matcap。
	/// </param>
	/// <param name="headerTemplate">所有 patch 共用的头部模板；<c>null</c> 时由写入器退回 SDK 布局。</param>
	private sealed class MissingBaseTexturesException(IReadOnlyList<MissingBaseTexture> missing)
		: Exception(MissingBaseTexture.Describe(missing))
	{
		public IReadOnlyList<MissingBaseTexture> Missing { get; } = missing;
	}

	private static async ValueTask<VpkConversionOutcome> ConvertVpkAsync(
		CliInvocation invocation,
		string vpkPath,
		string outputDirectory,
		SourceMaterialSource materialBatch,
		bool scopedMaterials,
		RetargetInputs? matcapModel,
		byte[]? headerTemplate,
		string? modelStem = null,
		string? treatAs = null,
		CancellationToken cancellationToken = default)
	{
		var options = invocation.Options;
		var full = Path.GetFullPath(vpkPath);
		Directory.CreateDirectory(outputDirectory);

		// ① 识别类型。默认**只看有没有 `.mdl`**：含模型就出 unit patch，否则按材质/贴图包处理。
		//
		// 但"有 .mdl"不等于"是角色"：整合包里常见"材质包里塞了摆姿势的展示模型 / 动画模型"的包
		// （实测 `基础材质` 有 78 个 VMT + 5 个 mdl，其中 `ko_chiffon_aw/3.mdl` 骨骼数是 0，直接读炸）。
		// 那种包其实是主材质，硬按模型转只会失败。规划阶段靠"材质目录对得上哪个模型"已经认出来了，
		// 所以这里允许调用方用 `--treat-as` 把结论显式传进来，不在转换阶段再猜一次。
		bool isModel;
		// 逐 VPK 的结论优先（`--treat-as-list`），其次才是整次调用统一给的 `--treat-as`。
		var declaredTreatAs = treatAs ?? options.TreatAs;
		if (string.Equals(declaredTreatAs, "model", StringComparison.OrdinalIgnoreCase))
		{
			isModel = true;
		}
		else if (string.Equals(declaredTreatAs, "material", StringComparison.OrdinalIgnoreCase))
		{
			isModel = false;
		}
		else
		{
			using var probe = VpkArchive.Open(full);
			isModel = probe.WithExtension("mdl").Any();
		}

		// 作用域视图：自身优先、整批兜底。**"只含自己的资源"能成立，全靠它。**
		var scope = scopedMaterials ? materialBatch.ScopedTo(full) : null;
		if (!isModel && scope is not null && scope.OwnedVmtNames.Count == 0 && scope.OwnedVtfNames.Count == 0)
			throw new CliUserException("VpkNotConvertible",
				$"{Path.GetFileName(full)} 里既没有 .mdl，也没有 .vmt/.vtf —— 没有可转换的内容。");

		var materialSource = scope ?? materialBatch;

		// ② 材质工具链。只有真要造材质时才需要（纯模型、且队列里一个 VMT 都没有时不需要）。
		SourceMaterialConverter? materialConverter = null;
		if (materialSource.VmtCount != 0 || (scope is not null && scope.OwnedVtfNames.Count != 0))
		{
			var encoderPath = Bc7Encoder.Locate(Environment.GetEnvironmentVariable("HD2_TEXCONV"));
			// 材质模板已随程序集内置，不会缺；这里只挡 texconv。
			var templates = Hd2MaterialTemplateLibrary.Locate();
			if (encoderPath is null)
				throw new CliUserException("MaterialToolchainMissing",
					$"缺少材质工具链：texconv 未找到（找过 {Bc7Encoder.DescribeSearchLocations()}）。"
					+ "这是发布包缺文件，不是这个包本身的问题。");
			var encoder = new Bc7Encoder(encoderPath);

			// matcap 平均色要按**三角形面积加权**算，所以需要几何——用队列里那个模型的。
			// 只有真的命中 matcap 规则（tint ≥ 0.9）的材质才会被解码。
			IReadOnlyDictionary<string, double[]>? matcapMeans = null;
			Func<string, UvNormalMap?>? WorldNormal = null;
			if (matcapModel is not null)
			{
				var names = new List<string>(matcapModel.Model.MaterialPaths);
				if (scope is not null)
					names.AddRange(scope.OwnedVmtNames);
				matcapMeans = SourceMaterialConverter.ComputeMatCapMeans(
					materialSource, matcapModel.Geometry, names, encoder);
				var indexOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
				for (var i = 0; i < matcapModel.Model.MaterialPaths.Count; i++)
					indexOf[Path.GetFileNameWithoutExtension(VmtDocument.NormalizePath(matcapModel.Model.MaterialPaths[i]))] = i;
				var uvNormalCache = new System.Collections.Concurrent.ConcurrentDictionary<string, UvNormalMap?>(StringComparer.OrdinalIgnoreCase);
				WorldNormal = stem => uvNormalCache.GetOrAdd(stem, key => indexOf.TryGetValue(key, out var index)
					? UvNormalBake.Bake(matcapModel.Geometry, index)
					: null);
			}

			materialConverter = new SourceMaterialConverter(materialSource, encoder, templates,
				// 压暗默认关闭：它改的是**观感**而不是正确性，不擅自打开。
				options.AlbedoFactor is { } factor ? new AlbedoAdjustment(AlbedoDarkenMode.Multiply, factor) : null,
				matcapMeans,
				// matcap 怎么处理。`albedo` 让"只换 matcap"的包（C1/C2 那种）成为真正可换的 patch。
				options.Matcap?.ToLowerInvariant() switch
				{
					"albedo" => MatCapMode.Albedo,
					"metal" => MatCapMode.Metal,
					_ => MatCapMode.Bake,
				},
				// 命名空间：一批共用一个 token（见 Hd2AssetId.NamespaceFor）。
				ResolveIdNamespace(options),
				ResolveCutoutStrategy(options),
				options.MatcapGain ?? 1.0,
				ResolveAlphaExperiment(options),
				options.DitherScale ?? 1,
				options.DitherDensity ?? 0.75,
				ResolveDitherPattern(options),
				options.MetalRoughness ?? MaterialAppearance.DefaultMetalRoughness,
				ResolveMetalCutout(options),
				ResolveCutoutTemplate(options),
				options.NormalFlipY ?? false,
				noDrawPolicy: ResolveNoDrawPolicy(options),
				// 几何已被 CutoutMesh 裁开的材质：不再写 alpha 测试（见 --cutout-geometry）。
				opaqueMaterials: ResolveCutoutGeometryMaterials(options),
				worldNormalFactory: WorldNormal);
		}

		// ── 材质 / 贴图包：不出 Unit，只出这个 VPK 自己的材质与贴图 ──
		if (!isModel)
		{
			// 材质预设：这个材质 VPK 服务的是队列里那个模型，它声明了几套配色由**模型的 skin family 表**决定。
			// 只有材质包、没有模型时给 null ⇒ 与以前一样，一个 VPK 一个材质 patch。
			var presets = ResolveMaterialPresets(matcapModel, materialSource);

			var materialPackage = await new VpkPatchAssembler().AssembleAsync(
				[], null, null, null, headerTemplate, outputDirectory, null, string.Empty,
				cancellationToken: cancellationToken,
				materialConverter: materialConverter,
				materialPackFileName: $"{ArmorArchiveHex}.patch_0",
				materialScope: scope,
				materialPresets: presets,
				noDrawPolicy: ResolveNoDrawPolicy(options),
				idNamespace: ResolveIdNamespace(options),
				mergeHeadIntoTorso: MergeHeadIntoArmour(invocation.Options),
				onProgress: ReportAssembleProgress).ConfigureAwait(false);

			return new(full, "material", outputDirectory, null, 0, 0, materialPackage,
				string.Empty, string.Empty, new Dictionary<BodyRegion, UnitDonor>(), null);
		}

		// ── 模型包：出 Unit（+ 可选合并材质包，只有旧路径会给 materialScope = null） ──
		var workspace = CliWorkspace.Open(options);
		var gameData = workspace.GameDataRoot
			?? throw new CliUserException("GameDataRequired",
				"转换需要 --game-data <游戏 data 目录>：外壳 Unit 与 avatar 骨架都从游戏本体读。");

		var inputs = SourceRetargetPipeline.LoadSource(full, modelStem);
		var missingBaseTextures = VpkImportPlanner.FindMissingBaseTextures(materialSource, inputs.Model.MaterialPaths);
		if (missingBaseTextures.Count != 0)
			throw new MissingBaseTexturesException(missingBaseTextures);
		var avatar = await ResolveAvatarTransformInfoAsync(options, gameData).ConfigureAwait(false);
		var rig = SourceRetargetPipeline.LoadRigFromTransformInfo(avatar, ResolveBoneHashPath(options, workspace));
		// 镂空 → 几何（`--cutout-geometry`）。
		//
		// **必须在这里**：`Run` 与 `SourceSegmentation.Split` 都会按下标引用这套几何，
		// 在装配器里裁会让计划里的三角形下标失效（实测 KeyNotFoundException: 116519 …）。
		// 裁完几何本身没有洞，材质就可以走 `advanced` 拿到真正的金属度 —— 这是 HD2 里
		// 「镂空 + 金属」唯一能同时满足的路。
		var cutoutStems = ResolveCutoutGeometryMaterials(options);
		if (cutoutStems.Count > 0 && materialConverter is not null)
		{
			var (cutGeometry, cuts) = CutoutMesh.Cut(
				inputs.Geometry,
				inputs.Model.MaterialPaths,
				materialConverter.TryCreateAlphaSampler,
				cutoutStems);
			foreach (var item in cuts)
			{
				Console.Error.WriteLine(item.Skipped is null
					? $"裁镂空 {item.Material}：{item.Before} → {item.After} 面（材质改用 advanced）"
					: $"裁镂空 {item.Material}：跳过（{item.Skipped}）");
			}

			// **裁切阶段的结论必须回传给材质层。**
			// 几何被跳过了（"裁了会打穿"），材质那边如果照样按 alphaclip 硬裁，画面上照样是筛子 ——
			// 实测 MourningVeil 的月牙/耳坠就是这样：几何保住了，材质还是把它裁成一片洞。
			materialConverter.AddOpaqueMaterials(
				cuts.Where(cut => cut.Skipped is not null).Select(cut => cut.Material));

			inputs = inputs with { Geometry = cutGeometry };
		}
		else if (materialConverter is not null)
		{
			// 几何裁切没开，但材质层的 alphaclip **默认是开的** —— 所以这里必须补一次"只测量"：
			// 按每件自己的 UV 采一遍底色 alpha，把"裁下去会打穿"的件回传给材质层按不透明处理。
			// 实测 MourningVeil：月牙挂饰 55%、挂钟耳坠 40% 的顶点落在 alpha≈0 的一侧，
			// 照裁就是一片完整的件被打成筛子。
			var measured = CutoutMesh.Measure(
				inputs.Geometry,
				inputs.Model.MaterialPaths,
				materialConverter.TryCreateAlphaSampler,
				inputs.Model.MaterialPaths.Select(CutoutMesh.StemOf).ToArray());

			// 2026-11-14：不再按统计量判定该不该镂空。
			var holey = Array.Empty<CutoutMesh.MaterialAlpha>();
			foreach (var item in holey)
			{
				Console.Error.WriteLine(
					$"不镂空 {item.Material}：alpha 只有 {item.Inside * 100.0 / item.Total:F0}% 的顶点可见"
					+ $"（{item.Inside}/{item.Total}）—— 裁了会把件打穿，按不透明处理");
			}

			materialConverter.AddOpaqueMaterials(holey.Select(item => item.Material));

			// **交接给材质包那一条链。**
			//
			// 材质 VPK（B1/B2/B3…）里没有 .mdl/.vvd/.vtx ⇒ 那条链上 `inputs.Geometry` 是空的，
			// 本地根本测不出这份判据 —— 而进 patch 的材质恰恰是那条链造的。
			// `mod rebuild` 给所有 VPK 传的是**同一个** `--output`，所以在这里落一份清单，那边读它。
			//
			// 实测背景（2026-11-14）：月牙挂饰 55%、挂钟耳坠 40% 的顶点落在 alpha≈0 的一侧，
			// 照裁就是一片完整的件被打成筛子。
			if (holey.Length > 0)
			{
				var handoff = Path.Combine(Path.GetFullPath(outputDirectory), CutoutOpaqueFileName);
				Directory.CreateDirectory(Path.GetDirectoryName(handoff)!);
				File.WriteAllLines(handoff, holey.Select(item => item.Material), new System.Text.UTF8Encoding(false));
				Console.Error.WriteLine(
					$"镂空判据已写入 {handoff}（{holey.Length} 个材质按不透明处理）");
			}
		}

		// 头部缩放：只在显式给了 `--head-scale` 时才构造一份 options —— 其余字段继续用
		// RetargetOptions 的默认值（那就是发货配置），不传时行为与以前逐字节一致。
		var retargetOptions = options.HeadScale is { } headScale
			? new RetargetOptions { HeadScale = headScale }
			: null;
		var retarget = SourceRetargetPipeline.Run(inputs, rig, null, retargetOptions);

		var split = SourceSegmentation.Split(
			inputs.Model, inputs.Geometry, new BodyRegionResolver(rig), retarget.Resolved);

		// 配件处理。**默认 merge**：把配件并进它主导部位的那份本体，仍然出七份 Unit，
		// 但模型是完整的。
		//
		// 为什么默认不是"丢掉"：丢掉会让模型缺件，于是"材质对不对"和"Unit 注册对不对"
		// 两件事缠在一起，一件都查不了。默认 merge 先把材质这条路验干净。
		// 为什么默认也不是 all：几十个 Unit 要求游戏侧能正确注册并开关，那一层还没验证通过，
		// 而它的失败现象是"整件身体不见了"——那种失败会把材质的问题一起遮住。
		var wanted = options.Components;
		IEnumerable<MeshGroup> selected;
		IReadOnlyList<MeshGroup> bodyGroupSwitchCandidates;
		// 切分/合并自己看到的取舍（哪些部位没有固定本体、哪些变体没并进去）。
		// 这些是"产物看起来正常但模型缺了一块"的唯一线索，必须跟着报告走。
		//
		// merge 模式下只用合并给的说明：切分那句"部位 X 没有任何三角形"在补位成功之后
		// 就不再是结论（部位是有的，只是没长在固定 bodypart 里），留着会让通知里出现
		// 六条自相矛盾的告警。
		var segmentationNotes = new List<string>();
		// bodygroup 变体 → section 分段。只有 merge 那条路会给（其它模式把每个部件当独立 Unit，
		// 变体天然分开，不需要按段再分一次）。
		IReadOnlyDictionary<int, int>? variantByTriangle = null;
		IReadOnlySet<int>? defaultOffVariants = null;
		if (string.IsNullOrWhiteSpace(wanted) || wanted.Equals("merge", StringComparison.OrdinalIgnoreCase))
		{
			// 传 `split.VertexRegions`：按**三角形**归位，而不是整组取主导区域。
			// 衣服式模型（bodypart 是素体/bodyacc/手套/袖套…，没有左右腿）只有这样才能
			// 把几何分进全部七个槽 —— 见 SourceSegmentation.MergeComponentsIntoBodyParts。
			var merged = SourceSegmentation.MergeComponentsIntoBodyParts(
				inputs.Geometry, split.Groups, split.VertexRegions);
			segmentationNotes.AddRange(merged.Notes);
			selected = merged.Groups;
			bodyGroupSwitchCandidates = merged.KeptComponents;
			variantByTriangle = merged.VariantByTriangle;
			defaultOffVariants = merged.DefaultOffVariants;
		}
		else if (wanted.Equals("none", StringComparison.OrdinalIgnoreCase))
		{
			segmentationNotes.AddRange(split.Diagnostics);
			selected = split.Groups.Where(group => group.Kind == MeshGroupKind.BodyPart);
			bodyGroupSwitchCandidates = [];
		}
		else if (wanted.Equals("all", StringComparison.OrdinalIgnoreCase))
		{
			segmentationNotes.AddRange(split.Diagnostics);
			selected = split.Groups;
			bodyGroupSwitchCandidates = split.Groups;
		}
		else
		{
			segmentationNotes.AddRange(split.Diagnostics);
			var names = wanted.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				.ToHashSet(StringComparer.OrdinalIgnoreCase);
			selected = split.Groups.Where(group =>
				group.Kind == MeshGroupKind.BodyPart || names.Contains(group.Name));
			bodyGroupSwitchCandidates = split.Groups.Where(group =>
				group.Kind == MeshGroupKind.Component && names.Contains(group.Name)).ToArray();
		}

		var selectedGroups = selected.ToArray();

		var snapshot = await CliEquipmentFacts.LoadAsync(
				new StoragePaths(workspace.ManagerRoot ?? Directory.GetCurrentDirectory(), workspace.LibraryRoot), default).ConfigureAwait(false);
		var facts = CliEquipmentFacts.Project(snapshot, null, null);
		var (donorCandidates, missing) = CliSourceConvert.SelectDonors(
			facts.Kits, CliSourceConvert.ParseExplicitDonors(options.Donor));
		if (missing.Count != 0)
			throw new CliUserException("DonorMissing", $"游戏装备表里找不到这些部位的外壳 Unit：{string.Join("、", missing)}。");

		var (donors, donorFailures) = await CliSourceConvert.LoadDonorsAsync(gameData, donorCandidates, default).ConfigureAwait(false);
		if (donorFailures.Count != 0)
			throw new CliUserException("DonorUnusable", $"这些部位找不到可用的外壳 Unit（需要带槽位记录）：{string.Join("、", donorFailures)}。");

		var unitIdentities = ResolveUnitIdentities(invocation.Options);
		var plans = selectedGroups.SelectMany(group =>
		{
			var donor = donors[group.Region];
			var slotName = CliSourceConvert.SlotNames[group.Region];
			var pieceType = group.Kind == MeshGroupKind.BodyPart ? "Undergarment" : "Armor";
			var ids = LookupIdentities(unitIdentities, slotName);
			if (ids.Count == 0)
				return [new VpkUnitPlan(group, donor, slotName, pieceType)];
			return ids.Select(id => new VpkUnitPlan(group, donor, slotName, pieceType, id)).ToArray();
		}).ToArray();

		headerTemplate ??= (await new HD2ModAdaptation.PatchReconstruction.GameDataPackageResolver(gameData)
			.GetPackageTocAsync(donorCandidates.Values.First()[0].ArchiveId).ConfigureAwait(false))?.Data;

		// 素体 Key 由调用方生成：它要同时出现在 Patch 的 Unit 归属与工作区的素体定义里。
		// 输出目录里已经有 `custom-model.json` 时**复用它**（model key + unit id 基）。
		//
		// 为什么：重跑同一个目录应当是**原地替换**，而不是新建一个模型。
		// 否则 unit id 会重新随机 —— 工作区里那些映射全部失效，得重新映射；
		// 而且工作区会多出一条重复的模型记录。
		//
		// unit id 的生成是 `seed + index`（index 从 1 起），所以最小那个 id 减 1 就是 seed。
		// 显式 `--reuse-model` 时改用调用方指定的那份（重构建就靠它把 id 接上）。
		string? reusedModelKey = null;
		ulong? reusedUnitIdSeed = null;
		var existingModelPath = ResolveReuseModelPath(options, outputDirectory);
		if (existingModelPath is not null)
		{
			using var existingDocument = System.Text.Json.JsonDocument.Parse(File.ReadAllText(existingModelPath));
			if (existingDocument.RootElement.TryGetProperty("key", out var existingKeyElement))
				reusedModelKey = existingKeyElement.GetString();
			if (existingDocument.RootElement.TryGetProperty("pieces", out var existingPiecesElement))
			{
				var smallest = ulong.MaxValue;
				foreach (var pieceElement in existingPiecesElement.EnumerateArray())
				{
					if (pieceElement.TryGetProperty("unit", out var unitElement)
						&& ulong.TryParse(unitElement.GetString(),
							System.Globalization.NumberStyles.HexNumber,
							System.Globalization.CultureInfo.InvariantCulture, out var existingUnitId)
						&& existingUnitId < smallest)
					{
						smallest = existingUnitId;
					}
				}

				if (smallest != ulong.MaxValue)
					reusedUnitIdSeed = (smallest - 1) & 0x7fffffffffff0000UL;
			}
		}

		var modelKey = reusedModelKey ?? "custom-" + Guid.NewGuid().ToString("N");
		var displayName = string.IsNullOrWhiteSpace(options.Name)
			? Path.GetFileNameWithoutExtension(full)
			: options.Name.Trim();

		// 告诉转换器"模型直接引用了哪些材质"：它据此决定"include 链中间层"能不能安全跳过。
		// 少了这一条，一份既被别的 VMT include、模型又直接引用的材质会被当成中间层悄悄跳过 ——
		// 那会让模型的材质表里留一个没写出去的 id。
		if (materialConverter is not null)
			materialConverter.ModelMaterialNames = inputs.Model.MaterialPaths;

		var package = await new VpkPatchAssembler().AssembleAsync(
			plans, retarget, inputs.Geometry, avatar, headerTemplate,
			outputDirectory, $"{ArmorArchiveHex}.patch_0", modelKey,
			cancellationToken: cancellationToken,
			sourceMaterialNames: inputs.Model.MaterialPaths,
			materialConverter: materialConverter,
			unitIdSeed: reusedUnitIdSeed,
			materialScope: scope,
			eyeFrame: EyeFrame.FromBones(inputs.Model.Bones),
			noDrawPolicy: ResolveNoDrawPolicy(options),
			// 把这些材质（--cutout-geometry）的镂空裁成几何：裁完才能走 advanced 拿金属度。
			cutoutGeometryMaterials: ResolveCutoutGeometryMaterials(options),
			idNamespace: ResolveIdNamespace(options),
			mergeHeadIntoTorso: MergeHeadIntoArmour(invocation.Options),
			// bodygroup 变体：让同一个材质下的不同变体各成一段，并把非默认变体标成"默认关"。
			variantByTriangle: variantByTriangle,
			defaultOffVariants: defaultOffVariants,
				onProgress: ReportAssembleProgress).ConfigureAwait(false);

		if (segmentationNotes.Count != 0)
			package = package with { Warnings = [.. package.Warnings, .. segmentationNotes] };

		// 顺手产出 `sections.json`：这个 patch 里每个 unit 的每个 section 落在 TOC 的哪个偏移、
		// 原本的 numIndices 是多少。管理器的"衣物装饰组件"树靠它画，烘焙靠它写回原值。
		//
		// 为什么由转换器产出而不是管理器现算：偏移是**这次构建**的产物，重转一次就全变；
		// 让产物自己带着这份表，两边才不会各算一份然后对不上。
		if (package.IsValid && package.TocPath is not null)
		{
			try
			{
				// 名字表：只用于界面显示（"哪一块是猫耳"），不参与任何偏移计算。
				// 拿不到名字的表仍然可用，只是界面只能显示数字——所以这里失败也绝不阻断。
				var unitNames = package.Units
					.Where(unit => unit.IsValid && !string.IsNullOrWhiteSpace(unit.Name))
					.GroupBy(unit => unit.UnitId, StringComparer.OrdinalIgnoreCase)
					.ToDictionary(group => group.Key, group => group.First().Name, StringComparer.OrdinalIgnoreCase);
				var materialNames = package.Materials
					.GroupBy(item => item.MaterialId)
					.Where(group => group.Key != 0)
					.ToDictionary(
						group => "0x" + group.Key.ToString("x16", System.Globalization.CultureInfo.InvariantCulture),
						group => Path.GetFileNameWithoutExtension(
							VmtDocument.NormalizePath(group.First().SourceMaterialName)),
						StringComparer.OrdinalIgnoreCase);
				// 逐节的源材质名：能分开"共用一张底色的几个部件"（猫耳 / 尾巴 / 白衣服都指 C_White_A）。
				// 没有它，组件开关只能落到"按材质 id 反查到的第一个名字"上，关一个会连带关一片。
				var sectionNames = package.Units
					.Where(unit => unit.IsValid && unit.SectionSources.Count != 0)
					.GroupBy(unit => unit.UnitId, StringComparer.OrdinalIgnoreCase)
					.ToDictionary(
						group => group.Key,
						group => (IReadOnlyList<HD2ModCore.Domain.WardrobeSectionSourceName>)group.First().SectionSources
							.Select(source => new HD2ModCore.Domain.WardrobeSectionSourceName(
								source.MaterialName,
								source.MaterialId == 0
									? string.Empty
									: "0x" + source.MaterialId.ToString("x16", System.Globalization.CultureInfo.InvariantCulture))
							{
								DefaultDisabled = source.DefaultDisabled,
							})
							.ToArray(),
						StringComparer.OrdinalIgnoreCase);

				var built = await HD2ModCore.Infrastructure.WardrobeSectionMapFile
					.BuildAsync(package.TocPath, cancellationToken, unitNames, materialNames, sectionNames).ConfigureAwait(false);
				await HD2ModCore.Infrastructure.WardrobeSectionMapFile
					.WriteAsync(
						Path.Combine(Path.GetDirectoryName(package.TocPath)!, HD2ModCore.Infrastructure.WardrobeSectionMapFile.FileName),
						built.Document,
						cancellationToken).ConfigureAwait(false);
			}
			catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
			{
				// 这张表是**可选的增强**：产不出来不该让整次转换失败，但要让人看得见。
				Console.Error.WriteLine($"⚠️ 没能产出 sections.json（衣物装饰组件树将不可用）：{exception.Message}");
			}
		}

		// 顺手把物理参数 rig 落在 patch 旁边——它比"重读来源 VPK"多带一样东西：**链根锚点名**。
		//
		// 为什么不在这一步直接嵌进 `.gpu_resources`：转换阶段往那儿追加字节会让后续受管步骤
		// 记账错位（历史症状：材质整体投递失败、面部品红）。嵌入由导入末尾的
		// `physbone embed-mod` 做，它读这份文件；而锚点名只有重定向这一刻算得出来
		// （embed-mod 只看得到来源 VPK，看不到 HD2 骨架）。
		//
		// 为什么需要锚点名：容器里的骨记录存的是**源侧**父骨名，而源骨架有一批骨在 HD2 侧不存在
		// （无名骨 source_extra_90、非 Biped 命名的 UN_Skirt_R_02…）。运行时的映射表只认
		// ValveBiped，查不到就退化成"把源骨名当 HD2 骨名查"，必然查不到 ⇒ 整条链记「缺锚点」
		// 被跳过。实测一份裙子上 25 条链死 5 条。
		if (package.IsValid && retarget is not null && retarget.ExtraBones.Count > 0)
		{
			try
			{
				PhysBoneRigSidecar.Write(
					outputDirectory,
					SourceModelInspector.JiggleFacts(inputs.Model),
					retarget.JiggleAnchors);
			}
			catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
			{
				// 不阻断转换：网格和材质都是好的，只是裙摆那类链会缺锚点被运行时跳过。
				// 但必须喊出来——这条消息是"某块布不晃"的唯一线索。
				Console.Error.WriteLine(
					$"⚠️ 没能产出 {PhysBoneRigSidecar.FileName}（链根会缺锚点，裙摆/缎带一类可能不晃）：{exception.Message}");
			}
		}

		// 登记素体。**只写工作区**（`<mod库>/.hd2modmanager/armor-registry.workspace.json`），
		// 由管理器自己把它编译成 `armor-registry.protocol`——直接改协议文件会被下一次应用覆盖。
		string? registryError = null;
		if (package.IsValid && workspace.ManagerRoot is not null && workspace.LibraryRoot is not null)
		{
			try
			{
				var registry = new RuntimeArmorRegistryService(
					new StoragePaths(workspace.ManagerRoot, workspace.LibraryRoot),
					options.RegistryRoot);
				// 同第一个登记点：**先读工作区，已有的名字优先**（用户可能在护甲映射页改过名）。
				var latest = await registry.ReadSnapshotAsync(default).ConfigureAwait(false);
				var existingDefinitions = latest.Document.ModelDefinitions;
				var registeredName = ResolveRegisteredModelName(displayName, existingDefinitions, modelKey);
				var model = new RuntimeArmorRegistryModel(
					modelKey,
					null,
					package.Units.Where(unit => unit.IsValid)
						.SelectMany(unit => unit.RegistryPieces.Select(piece =>
							new RuntimeArmorRegistryModelPiece(
								piece.Body, unit.UnitId, piece.Slot, piece.PieceType, IsDefaultBase: piece.IsDefaultBase)
									{ MovedFrom = piece.MovedFrom }))
						.ToArray(),
					registeredName);
				await File.WriteAllTextAsync(
					Path.Combine(outputDirectory, "custom-model.json"),
					JsonSerializer.Serialize(model, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }))
					.ConfigureAwait(false);
				// 同 key 已存在就**替换**，否则追加。
				// 追加会让"重跑同一个目录"在工作区里堆出重复的模型记录。
				var replaced = false;
				var merged = new RuntimeArmorRegistryModel[existingDefinitions.Count];
				for (var i = 0; i < existingDefinitions.Count; i++)
				{
					if (string.Equals(existingDefinitions[i].Key, model.Key, StringComparison.Ordinal))
					{
						merged[i] = model;
						replaced = true;
					}
					else
					{
						merged[i] = existingDefinitions[i];
					}
				}

				await registry.SaveWorkspaceAsync(
					latest.Document with
					{
						ModelDefinitions = replaced ? merged : [.. existingDefinitions, model],
					},
					default).ConfigureAwait(false);
			}
			catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException)
			{
				registryError = exception.Message;
			}
		}
		else if (package.IsValid)
		{
			registryError = "缺少 --manager-root 或 --library，无法写入素体工作区。";
		}

		return new(full, "model", outputDirectory, inputs.MdlPath, split.Groups.Count,
			selectedGroups.Length, package, modelKey, displayName, donors, registryError)
		{
			BodyGroupSwitches = BuildBodyGroupSwitches(inputs.Model, inputs.Geometry, bodyGroupSwitchCandidates),
		};
	}

	/// <summary>
	/// 把模型自带的 <c>$BodyGroup</c> 变体翻成"开关定义"（名字 + 它涉及的材质裸名）。
	/// <para>
	/// <b>为什么要这一步。</b>section 切换的机制一直都在（<c>components.json</c> + 把 section 的
	/// <c>numIndices</c> 清零），但今天只有 `XXX关.vpk` 那种 `$no_draw` 包能产出组 ——
	/// 于是"开关写在 mdl 的 bodygroup 里、没有配套开关包"的模型（实测 Serenade：23 个变体）
	/// 一个开关都没有。而 bodygroup 就在模型自己身上，重建时随时能再推导一次，不需要保存任何额外文件。
	/// </para>
	/// <para>
	/// 判据全部来自转换器已经解析好的结构：<see cref="MeshGroupKind.Component"/> 的每一组就是一个变体，
	/// 它的三角形指向 mdl 材质表里的下标；材质名与 `sections.json` 的 <c>sourceMaterial</c> 同源
	/// （<c>inputs.Model.MaterialPaths</c>），所以后面按名字 join 一定对得上。
	/// </para>
	/// </summary>
	private static List<CliSectionGroupResolver.ComponentSwitchDefinition> BuildBodyGroupSwitches(
		SourceModelDocument model,
		SourceGeometry geometry,
		IReadOnlyList<MeshGroup> groups)
	{
		var definitions = new List<CliSectionGroupResolver.ComponentSwitchDefinition>();
		foreach (var group in groups)
		{
			if (group.Kind != MeshGroupKind.Component) continue;
			var materials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (var index in group.TriangleIndices)
			{
				if (index < 0 || index >= geometry.Triangles.Count) continue;
				var materialIndex = geometry.Triangles[index].MaterialIndex;
				if (materialIndex < 0 || materialIndex >= model.MaterialPaths.Count) continue;
				var bare = Path.GetFileNameWithoutExtension(model.MaterialPaths[materialIndex]);
				if (!string.IsNullOrWhiteSpace(bare)) materials.Add(bare);
			}

			if (materials.Count == 0) continue;
			definitions.Add(new CliSectionGroupResolver.ComponentSwitchDefinition(
				group.Name,
				"模型自带 bodygroup",
				[.. materials.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)],
				SectionGroupSource.BodyGroup));
		}

		return definitions;
	}

	/// <summary>
	/// 取 HD2 avatar Unit 的骨架变换（重定向的目标骨架）。
	/// <para>
	/// <b>顺序：显式 <c>--avatar-toc</c> → 游戏自己的 avatar 归档。</b>
	/// 显式文件存在的唯一理由是"让 C# 与 Python 实验线吃同一份输入"，对拍才有意义；
	/// 生产路径（尤其是管理器导入）不该要求用户先导出一个 TocData——GUI 里没有这种操作。
	/// </para>
	/// <para>
	/// avatar 是游戏资源，归档 <c>18235e0c9ec0e636</c>、Unit <c>0x4d1c334d294dfa97</c>。
	/// 从 <c>--game-data</c> 直接读，读到什么就是什么，不做任何兜底猜测。
	/// </para>
	/// </summary>
	private static async ValueTask<HD2ModAdaptation.PatchReconstruction.UnitMesh.UnitTransformInfo> ResolveAvatarTransformInfoAsync(
		CliGlobalOptions options,
		string gameData)
	{
		if (!string.IsNullOrWhiteSpace(options.AvatarToc))
		{
			if (!File.Exists(options.AvatarToc))
				throw new CliUserException("AvatarTocNotFound", $"找不到 --avatar-toc 指定的文件：{options.AvatarToc}");
			return HD2ModAdaptation.PatchReconstruction.UnitMesh.UnitMeshReader.ReadTransformInfoFromUnitToc(
				File.ReadAllBytes(options.AvatarToc));
		}

		try
		{
			var reader = new HD2ModAdaptation.PatchReconstruction.UnitMesh.Canonical.CanonicalAvatarRigReader(
				new HD2ModAdaptation.PatchReconstruction.GameDataPackageResolver(gameData));
			return await reader.ReadTransformInfoAsync(cancellationToken: default).ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is IOException or InvalidDataException
			or FileNotFoundException or KeyNotFoundException or UnauthorizedAccessException)
		{
			throw new CliUserException("AvatarTocRequired",
				"找不到 avatar 骨架：可以用 --avatar-toc 显式指定，或确认 --game-data 指向完整的游戏 data 目录。"
				+ $"（{exception.Message}）");
		}
	}

	/// <summary>
	/// 骨名哈希表（`hash name` 逐行）。重定向**必须**有它——骨架里只有哈希、没有名字，
	/// 而"按名字找骨"是这个算法的全部依据。
	/// <para>
	/// 顺序：显式 <c>--bone-hash</c> → 管理器自己的 <c>data/resources/bonehash.txt</c>
	/// → 程序目录下的 <c>Resources/AssetMetadata/bonehash.txt</c>。
	/// </para>
	/// <para>
	/// <b>找不到就明确报错，绝不退回"没有名字的骨架"。</b>那样会在半路抛一个
	/// <c>The given key 'spine1' was not present in the dictionary</c>——一个跟骨名毫无关系的错，
	/// 谁都得从头查。
	/// </para>
	/// </summary>
	private static string ResolveBoneHashPath(CliGlobalOptions options, CliWorkspace workspace)
	{
		var candidates = new List<string?>
		{
			options.BoneHash,
			workspace.ManagerRoot is null ? null : new StoragePaths(workspace.ManagerRoot, workspace.LibraryRoot).BoneHashesPath,
			// 程序目录这条路只在**开发布局**下等于管理器根；发布包里程序在 bin\ 下，
			// 所以要按布局反推（同 CliWorkspace 的默认值），否则这里永远差一级。
			Path.Combine(Hd2ModCliLocator.ResolveManagerRoot(), "data", "resources", "bonehash.txt"),
			Path.Combine(AppContext.BaseDirectory, "Resources", "AssetMetadata", "bonehash.txt"),
		};
		foreach (var candidate in candidates)
		{
			if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
				return candidate;
		}

		throw new CliUserException("BoneHashRequired",
			"找不到骨名哈希表（bonehash.txt）。重定向必须按骨名找骨，只有哈希是做不到的。"
			+ "请用 --bone-hash 指定，或确认 --manager-root 下存在 data/resources/bonehash.txt。");
	}

	/// <summary>
	/// 取一份游戏存档的 TOC 当所有 patch 的**头部模板**。
	/// <para>
	/// 模板只决定两件事：头部前缀长度（72 字节的 SDK 布局）与**类型顺序**。
	/// 15 个 patch 用同一个模板，包之间就只在内容上有差别——比对时不会被顺序差异干扰。
	/// </para>
	/// <para>拿不到就返回 <c>null</c>，写入器会退回 SDK 布局，不是错误。</para>
	/// </summary>
	private static async ValueTask<byte[]?> LoadPatchHeaderTemplateAsync(CliGlobalOptions options)
	{
		var workspace = CliWorkspace.Open(options);
		var gameData = workspace.GameDataRoot;
		if (string.IsNullOrWhiteSpace(gameData))
			return null;
		try
		{
			var snapshot = await CliEquipmentFacts.LoadAsync(
				new StoragePaths(workspace.ManagerRoot ?? Directory.GetCurrentDirectory(), workspace.LibraryRoot), default).ConfigureAwait(false);
			var (candidates, _) = CliSourceConvert.SelectDonors(CliEquipmentFacts.Project(snapshot, null, null).Kits);
			if (candidates.Count == 0)
				return null;
			var archiveId = candidates.Values.First()[0].ArchiveId;
			return (await new HD2ModAdaptation.PatchReconstruction.GameDataPackageResolver(gameData)
				.GetPackageTocAsync(archiveId).ConfigureAwait(false))?.Data;
		}
		catch (Exception exception) when (exception is IOException or InvalidDataException
			or InvalidOperationException or UnauthorizedAccessException or CliUserException)
		{
			// 头部模板是**可选**的：没有它就用 SDK 布局，转换照常进行。
			// 索引数据库缺失（ArmorIndexUnavailable）也属于"拿不到"，不能让它把整批转换打断。
			return null;
		}
	}

	/// <summary>规划结果里的一条（JSON 形状）。</summary>
	private static object ProjectVpkImportCandidate(VpkImportCandidate candidate) => new
	{
		vpk = candidate.VpkPath,
		name = Path.GetFileName(candidate.VpkPath),
		kind = candidate.Kind switch
		{
			VpkImportKind.CharacterModel => "model",
			VpkImportKind.Material => "material",
			// 开关包不是"不支持"：它被识别成了组件开关，只是不产出 patch。
			// 两者混成一个值会让管理器与日志把"这个包有用"报成"这个包没用"。
			VpkImportKind.ComponentSwitch => "componentSwitch",
			// 换贴图的开关：不是"不支持"，是"HD2 的 section 开关表达不了"。
			VpkImportKind.MaterialVariant => "materialVariant",
			_ => "unsupported",
		},
		displayName = candidate.DisplayName,
		// 这个 VPK 自带的 VMT 裸名。管理器用它做两件事：判断"这个开关包属于哪个模型主体"
		// （按材质求交，见 ComponentSwitchAttribution），以及解释"这个开关要藏的是哪些材质"。
		materials = candidate.OwnedMaterialNames
			.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
			.ToArray(),
		convertible = candidate.IsConvertible,
		signature = candidate.Signature is null
			? null
			: new
			{
				materials = candidate.Signature.MaterialCount,
				vertices = candidate.Signature.Lod0VertexCount,
				triangles = candidate.Signature.TriangleCount,
			},
		duplicateOf = candidate.DuplicateOfVpkPath,
		reason = candidate.SkipReason,
	};

	/// <summary>人类可读的规划：先说要转什么，再逐条说为什么跳过。</summary>
	private static string FormatVpkImportPlan(VpkImportPlan plan)
	{
		var lines = new List<string>
		{
			$"vpk2patch 规划：{plan.Candidates.Count} 个 VPK → 转换 {plan.Convertible.Count} 个，跳过 {plan.Skipped.Count} 个。",
		};

		// 分组先讲：用户关心的是"会得到几个主体、每个主体带哪些材质"，
		// 而不是逐条列 140 个文件。
		foreach (var group in plan.Groups)
		{
			lines.Add($"  【主体】{group.DisplayName}（命名空间来源：{group.IdNamespaceSource}）");
			lines.Add($"         材质包 {group.MaterialVpkPaths.Count} 个");
			if (group.MissingBaseTextures.Count > 0)
				lines.Add("         " + MissingBaseTexture.Describe(group.MissingBaseTextures));
		}
		if (plan.UnassignedMaterials.Count != 0)
		{
			lines.Add($"  ⚠️ {plan.UnassignedMaterials.Count} 个材质包认不出属于哪个主体，已跳过：");
			foreach (var path in plan.UnassignedMaterials)
				lines.Add($"     - {Path.GetFileName(path)}");
		}

		foreach (var candidate in plan.Convertible)
		{
			var kind = candidate.Kind == VpkImportKind.CharacterModel ? "模型" : "材质";
			var signature = candidate.Signature is null ? string.Empty : $"（{candidate.Signature}）";
			lines.Add($"  ✔ {Path.GetFileName(candidate.VpkPath)}  {kind}{signature}");
		}
		foreach (var candidate in plan.Skipped)
			lines.Add($"  ✘ {Path.GetFileName(candidate.VpkPath)}  {candidate.SkipReason}");
		return string.Join(Environment.NewLine, lines);
	}

	/// <summary>把一次产出投影成 JSON 友好的形状（**只放"能核对"的字段**）。</summary>
	private static object ProjectConversion(VpkConversionOutcome outcome)
	{
		var package = outcome.Package;
		return new
		{
			vpk = outcome.VpkPath,
			name = Path.GetFileName(outcome.VpkPath),
			kind = outcome.Kind,
			mdl = outcome.MdlPath,
			output = outcome.OutputDirectory,
			modelKey = string.IsNullOrEmpty(outcome.ModelKey) ? null : outcome.ModelKey,
			modelName = string.IsNullOrEmpty(outcome.ModelName) ? null : outcome.ModelName,
			unitPatch = package.TocPath is null ? null : Path.GetFileName(package.TocPath),
			materialPatch = package.MaterialPackPath is null ? null : Path.GetFileName(package.MaterialPackPath),
			// 材质预设：一个预设一个 patch。第一项是**基底**（装全部槽位），其余只装本族换掉的槽。
			// `materialPatch` 仍然只给第一个 —— 旧读方（含 `patches.json` 的旧解析）不必改。
			materialPatches = package.MaterialPackPaths.Select(Path.GetFileName).ToArray(),
			// 与 `materialPatches` 一一对应的预设名（派生自包内目录，如 white）。派生不出来就是空串，
			// 界面据此显示"预设 N"。要给的是**每一份 patch 一行名字**，所以按预设下标分组再取名。
			materialPresetNames = package.Materials
				.Where(item => item.PresetIndex is not null)
				.GroupBy(item => item.PresetIndex!.Value)
				.OrderBy(group => group.Key)
				.Select(group => group.Select(item => item.PresetName)
					.FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? string.Empty)
				.ToArray(),
			units = package.Units.Count,
			materials = package.MaterialCount,
			textures = package.TextureCount,
			groups = outcome.GroupCount,
			selected = outcome.SelectedCount,
			registryError = outcome.RegistryError,
			diagnostics = package.Diagnostics,
			// 降级问题：包写出来了，但这些没到位。**不能只放在 human 输出里**——
			// 管理器要靠它决定"导入成功但需要提示用户"。
			warnings = package.Warnings,
			// 跳过：源侧自己写着"别画"（$no_draw）。不是问题，别和警告混在一起。
			skipped = package.Skipped,
			// **材质总账**：模型要多少、真实落地多少、差的是哪三类。
			// 上机紫块只能靠这一份说清——"写了 31 个材质"本身看不出够不够。
			//
			// 三类缺口必须分开报，因为处理方式完全不同：
			//   · noDraw   ：源侧要求不绘制（$no_draw），我们的处理是剔掉几何 —— 正常；
			//   · fallback ：谁都没提供，已用**兜底灰材质**占位 —— 部件在，但颜色/图案都不对；
			//   · missing  ：连兜底都造不出来 —— 部件会被移除，最坏的一种。
			materialGap = package.MaterialGap is null
				? null
				: new
				{
					required = package.MaterialGap.RequiredCount,
					resolved = package.MaterialGap.ResolvedCount,
					unresolved = package.MaterialGap.UnresolvedCount,
					noDraw = package.MaterialGap.NoDraw,
					fallback = package.MaterialGap.FallbackMaterials,
					missing = package.MaterialGap.Missing,
				},
			// 这个 VPK 一个 patch 都没产出时的**一句话结论**（null 表示产出了东西）。
			note = outcome.Kind == "material" && package.TocPath is null && package.MaterialPackPath is null
				? "这个 VPK 里没有 HD2 能用的资源，因此没有产出 patch。" + ExplainNothingProduced(outcome)
				: null,
			// 逐 Unit
			unitDetails = package.Units.Select(unit => new
			{
				name = unit.Name,
				unit = "0x" + unit.UnitId,
				slot = unit.Slot,
				vertices = unit.VertexCount,
				triangles = unit.TriangleCount,
				toc = unit.TocBytes,
				gpu = unit.GpuBytes,
				pieces = unit.RegistryPieces.Select(piece => new { body = piece.Body, slot = piece.Slot, type = piece.PieceType }),
			}),
			// 逐材质：`emitted=false` 表示"算过 id 但没写进这个 patch"（模型 patch 就是这样）
			materialDetails = package.Materials.Select(item => new
			{
				index = item.SourceMaterialIndex,
				name = item.SourceMaterialName,
				baseTexture = item.BaseTexture,
				material = "0x" + item.MaterialId.ToString("x16"),
				template = item.TemplateName,
				emitted = item.Emitted,
				// **兜底灰占位**：`emitted=true` 且这一列为 true 的行，颜色/图案不是源侧那个材质。
				// 没有这一列，逐行核对时占位行和真实落地行长得一模一样。
				placeholder = item.Placeholder,
				mergedInto = item.MergedIntoSourceIndex,
				// 材质预设：这一行属于哪一套（null = 这次转换没有预设）。
				preset = item.PresetIndex,
				presetName = item.PresetName,
			}),
			// 逐贴图：`emitted=false` 的那条必须带理由，否则"少了一张"只能人肉比对
			textureDetails = package.Textures.Select(item => new
			{
				name = item.Name,
				texture = "0x" + item.Id.ToString("x16"),
				origin = item.Origin,
				emitted = item.Emitted,
				reason = item.Reason,
			}),
		};
	}

	/// <summary>
	/// 一个 VPK 什么 patch 都没产出时，给一句能对得上源侧意图的解释。
	/// <para>
	/// 实测的例子：Lunalice 的 F1/F2（"身体描边 / 身体描边无"）只带两张
	/// <c>*_outline_mask</c>，而这两张 VTF 本身是<b>截断的</b>（头写 512×512 BC4，
	/// 实际只有 16×16 缩略图）。就算它们完好，HD2 的 <c>advanced</c>/<c>alphaclip</c>
	/// 模板也<b>没有描边槽</b>——所以"描边开/关"在 HD2 里没有对应物，不是转换器的 bug。
	/// </para>
	/// </summary>
	private static string ExplainNothingProduced(VpkConversionOutcome outcome)
	{
		var names = outcome.Package.Textures.Select(item => item.Name).ToArray();
		var allOutlineMasks = names.Length != 0
			&& names.All(name => name.Contains("outline", StringComparison.OrdinalIgnoreCase));
		if (allOutlineMasks)
			return "它只带描边遮罩（`$outlinetexture`），而 HD2 的材质模板没有描边槽——" +
				"「描边开 / 描边无」在 HD2 里没有对应物。";

		// 纯着色器覆盖：包里每个 VMT 都只是改渲染参数（$phong / $rimlight / $halflambert…），
		// 展开 include 之后仍然没有 $basetexture。实测这类包（"默认着色器 / nekotoon 着色器"）
		// 一个材质都写不出来，而理由必须说清是"HD2 没有对应的着色参数"，
		// 不是"我们找不到东西"。
		var warnings = outcome.Package.Warnings;
		var onlyMissingBase = warnings.Count != 0
			&& warnings.All(warning => warning.Contains("$basetexture", StringComparison.Ordinal));
		if (onlyMissingBase && names.Length == 0)
			return "它是纯着色器覆盖：包里的材质只改渲染参数（$phong / $rimlight / $halflambert 之类），"
				+ "没有自己的底色贴图。HD2 的材质模板没有这些参数的位置，所以「换着色器」在 HD2 里没有对应物。";

		return names.Length == 0 ? string.Empty : $"涉及的贴图：{string.Join("、", names)}。";
	}

	/// <summary>人类可读输出。**逐 VPK 一行**，把"出了几个 unit / 几个材质 / 几张贴图"直接摆出来。</summary>
	private static string FormatVpk2Patch(
		IReadOnlyList<VpkConversionOutcome> results,
		IReadOnlyList<object> failures,
		string outputRoot,
		string? matcapModelPath)
	{
		var lines = new List<string>
		{
			$"vpk2patch：{results.Count + failures.Count} 个 VPK → {results.Count} 个 patch → {outputRoot}",
		};
		if (matcapModelPath is not null)
			lines.Add($"  matcap 的几何来源（队列里的模型）：{Path.GetFileName(matcapModelPath)}");
		lines.Add(string.Empty);

		foreach (var outcome in results)
		{
			var package = outcome.Package;
			var patch = package.TocPath is not null
				? Path.GetFileName(package.TocPath)
				: package.MaterialPackPaths.Count == 0
					? "（未写出）"
					: string.Join(" + ", package.MaterialPackPaths.Select(Path.GetFileName));
			var kind = outcome.Kind == "model" ? "模型" : "材质";
			lines.Add($"  {kind}  {Path.GetFileName(outcome.VpkPath)}");
			lines.Add($"        → {Path.GetFileName(outcome.OutputDirectory)}/{patch}"
				+ $"   unit={package.Units.Count}  材质={package.MaterialCount}  贴图={package.TextureCount}");

			// 材质预设：一个预设一个 patch（第 0 个是基底）。**必须点名**，否则用户不知道
			// 那几个多出来的 patch 是什么，也不知道基底不能关。
			if (package.MaterialPackPaths.Count > 1)
			{
				lines.Add($"        → {package.MaterialPackPaths.Count} 个材质 patch（一个预设一个；"
					+ "第 0 个是基底，装全部槽位，**必须一直启用**）");
				foreach (var preset in package.Materials
					.Where(item => item.PresetIndex is not null)
					.GroupBy(item => item.PresetIndex!.Value)
					.OrderBy(group => group.Key))
				{
					var presetName = preset.Select(item => item.PresetName).FirstOrDefault(name => !string.IsNullOrWhiteSpace(name));
					var label = presetName is null ? $"预设 {preset.Key}" : $"预设 {preset.Key}（{presetName}）";
					lines.Add($"          {label}：{preset.Select(item => item.MaterialId).Distinct().Count()} 个材质");
				}
			}

			if (outcome.Kind == "model")
			{
				foreach (var unit in package.Units)
				{
					var pieces = string.Join("+", unit.RegistryPieces.Select(piece =>
						$"{piece.Slot}/{piece.PieceType}{(piece.Body == 3 ? "Any" : piece.Body.ToString())}"));
					lines.Add($"        0x{unit.UnitId}  {unit.Name,-28} tri={unit.TriangleCount,-6} 注册={pieces}");
				}
			}

			// 只把"没写进去的贴图"逐条摆出来。写进去的不必刷屏，但没写的必须有理由。
			foreach (var texture in package.Textures.Where(item => !item.Emitted))
				lines.Add($"        · 未写入 {texture.Name}：{texture.Reason}");

			foreach (var diagnostic in package.Diagnostics)
				lines.Add($"        诊断：{diagnostic}");

			// 降级问题逐条摆出来。**它们不影响包写出来，但会影响上机观感**，
			// 所以不能只放进 JSON——人看的就是这一段。
			foreach (var warning in package.Warnings)
				lines.Add($"        ⚠️ {warning}");

			// 跳过的东西单独一段：它们是源侧本来的意思，不该用警告的口气说。
			foreach (var skip in package.Skipped)
				lines.Add($"        · 跳过：{skip}");

			// 材质总账。**一行说清"紫块/灰块从哪来"**：要多少 / 真实落地多少 / 差在哪一类。
			if (package.MaterialGap is { } gap && !gap.IsClean)
			{
				lines.Add($"        ⚠️ 材质总账：模型要 {gap.RequiredCount} 个，真实落地 {gap.ResolvedCount} 个"
					+ $"，差 {gap.UnresolvedCount} 个"
					+ $"（其中源侧 $no_draw 不绘制 {gap.NoDraw.Count} 个、"
					+ $"兜底灰占位 {gap.FallbackMaterials.Count} 个、真缺失 {gap.Missing.Count} 个）");
				if (gap.FallbackMaterials.Count != 0)
					lines.Add($"          兜底灰占位（部件在，但颜色/图案不是源侧那个材质）："
						+ $"{string.Join("、", gap.FallbackMaterials.Take(12))}"
						+ (gap.FallbackMaterials.Count > 12 ? $"…（共 {gap.FallbackMaterials.Count} 个）" : string.Empty));
				if (gap.Missing.Count != 0)
					lines.Add($"          真缺失（连兜底都做不出来，部件会被移除）：{string.Join("、", gap.Missing.Take(12))}"
						+ (gap.Missing.Count > 12 ? $"…（共 {gap.Missing.Count} 个）" : string.Empty));
				if (gap.NoDraw.Count != 0)
					lines.Add($"          $no_draw（源侧要求不绘制；按上面那行的策略落地）："
						+ $"{string.Join("、", gap.NoDraw.Take(8))}"
						+ (gap.NoDraw.Count > 8 ? $"…（共 {gap.NoDraw.Count} 个）" : string.Empty));
			}

			if (outcome.RegistryError is not null)
				lines.Add($"        ⚠️ 素体未登记：{outcome.RegistryError}");

			if (outcome.Kind == "material" && package.TocPath is null && package.MaterialPackPath is null)
				lines.Add($"        · 没有产出 patch。{ExplainNothingProduced(outcome)}");
		}

		foreach (var failure in failures)
			lines.Add($"  失败  {failure}");

		if (results.Count != 0)
		{
			lines.Add(string.Empty);
			lines.Add("每个 patch 只含**它自己那个 VPK** 的资源。启用时要按用户原本装 VPK 的组合一起启用——"
				+ "模型 patch 引用材质 patch 的 id，材质 patch 引用别的 VPK 提供的贴图。");
		}

		return string.Join(Environment.NewLine, lines);
	}

	/// <summary>把 VPK 文件名变成目录名：去掉 Windows 不接受的那些字符。</summary>
	private static string SafeDirectoryName(string name)
	{
		var invalid = Path.GetInvalidFileNameChars();
		var buffer = new System.Text.StringBuilder(name.Length);
		foreach (var character in name)
			buffer.Append(Array.IndexOf(invalid, character) >= 0 ? '_' : character);
		var result = buffer.ToString().Trim();
		return result.Length == 0 ? "vpk" : result;
	}

	/// <summary>
	/// `vpk2patch` 的前置条件体检：**一次报全**。
	/// <para>
	/// 以前它们是分散在各个转换点里抛的：先报缺骨名哈希表，补上 <c>--bone-hash</c> 之后才报
	/// 索引里没有装备关系表。每一条都要一轮完整往返，而 agent 的一轮往返很贵。
	/// </para>
	/// <para>
	/// 四项：游戏 data 目录、骨名哈希表、<c>--avatar-toc</c>（给了就必须存在）、资产索引。
	/// </para>
	/// <para>
	/// <b>资产索引只在批次里真的有模型时才查。</b>索引是用来选外壳 Unit 的（模型才需要）；
	/// 纯材质/贴图包以前不需要它，加一条无条件的检查会把它挡在门外 —— 那是把一个便利功能
	/// 变成一次回归。
	/// </para>
	/// </summary>
	private static async ValueTask EnsureVpk2PatchPrerequisitesAsync(
		CliGlobalOptions options,
		IReadOnlyList<string> vpkPaths,
		CancellationToken cancellationToken)
	{
		var workspace = CliWorkspace.Open(options);
		var problems = new List<string>();

		var gameData = workspace.GameDataRoot;
		var hasGameData = !string.IsNullOrWhiteSpace(gameData) && Directory.Exists(gameData);
		if (!hasGameData)
		{
			// 把"实际去读的那一份 settings.json"写进报错。
			// 1.5.5 的整批失败就卡在这里，而原话只说"让 --manager-root 下 settings.json 里的
			// 路径指对" —— 没人知道它到底在看哪个文件，于是把根目录猜错这件事完全隐形。
			var settingsPath = workspace.SettingsPath;
			var looked = settingsPath is null
				? string.Empty
				: File.Exists(settingsPath)
					? $"（已读到 {settingsPath}，但里面的 GameDataFolder 没配置或指向的目录不存在）"
					: $"（未找到管理器设置 {settingsPath}）";
			problems.Add("游戏 data 目录：未配置或不存在" + looked
				+ " → 用 --game-data <游戏 data 目录>，"
				+ "或让 --manager-root 下 settings.json 里的路径指对（外壳 Unit 与 avatar 骨架都从这里读）。");
		}

		try
		{
			ResolveBoneHashPath(options, workspace);
		}
		catch (CliUserException exception)
		{
			problems.Add("骨名哈希表：重定向按**骨名**找骨，没有它整批都做不成 → " + exception.Message);
		}

		if (!string.IsNullOrWhiteSpace(options.AvatarToc) && !File.Exists(options.AvatarToc))
			problems.Add($"--avatar-toc 指定的文件不存在：{options.AvatarToc}");

		// `--dry-run` 只做规划，不该被索引挡住；真转换也只有模型才需要索引。
		if (hasGameData && !options.DryRun && ContainsModel(vpkPaths))
		{
			try
			{
				var paths = new StoragePaths(
					workspace.ManagerRoot ?? Directory.GetCurrentDirectory(),
					workspace.LibraryRoot);
				await CliEquipmentFacts.LoadAsync(paths, cancellationToken).ConfigureAwait(false);
			}
			catch (CliUserException exception)
			{
				problems.Add("资产索引（装备关系表）：模型选外壳 Unit 要用它 → " + exception.Message);
			}
		}

		if (problems.Count == 0) return;
		throw new CliUserException("PrerequisitesMissing",
			$"转换缺少 {problems.Count} 项前置条件（一次列全，补齐后重跑同一条命令）："
			+ Environment.NewLine
			+ string.Join(Environment.NewLine, problems.Select((problem, index) => $"  {index + 1}. {problem}")));
	}

	/// <summary>批次里有没有模型包（含 <c>.mdl</c>）。判据与转换时用的那条一致。</summary>
	private static bool ContainsModel(IReadOnlyList<string> vpkPaths)
	{
		foreach (var path in vpkPaths)
		{
			try
			{
				using var probe = VpkArchive.Open(Path.GetFullPath(path));
				if (probe.WithExtension("mdl").Any()) return true;
			}
			catch (Exception exception) when (exception is IOException or InvalidDataException
				or UnauthorizedAccessException or NotSupportedException)
			{
				// 打不开的包交给转换阶段报它自己的错：这里只是"体检"，不该抢着下结论。
			}
		}
		return false;
	}

	private static async ValueTask<(CliWorkspace Workspace, CliLibraryState State)> LoadLibraryAsync(CliGlobalOptions options)
	{
		var workspace = CliWorkspace.Open(options);
		var state = await workspace.LoadLibraryAsync().ConfigureAwait(false);
		return (workspace, state);
	}

	/// <summary>
	/// 解析 Mod 选择器；找不到时用磁盘对照补一句可行动的诊断（快照是否过期）。
	/// <para>
	/// 为什么只有部分命令用它：补诊断需要库根目录，而 <c>ResolveMod</c> 只拿到节点字典。
	/// 先把 agent 最常用的那几条接上，其余按需推广——不做一次性 37 处改写。
	/// </para>
	/// </summary>
	private static HD2ModCore.Domain.ModNode ResolveModOrExplain(
		CliWorkspace workspace, CliLibraryState state, string selector)
	{
		try
		{
			return CliProjections.ResolveMod(state.Snapshot.Nodes, selector);
		}
		catch (CliUserException exception)
		{
			throw CliLibraryStateDiagnostics.Explain(workspace, state, selector, exception);
		}
	}

	private static void EnsureArmorRegistryReadOptions(CliGlobalOptions options, string command)
	{
		if (!string.IsNullOrWhiteSpace(options.ManagerRoot)
			|| !string.IsNullOrWhiteSpace(options.Library)
			|| !string.IsNullOrWhiteSpace(options.GameData)
			|| !string.IsNullOrWhiteSpace(options.Output)
			|| !string.IsNullOrWhiteSpace(options.Plan)
			|| options.Overwrite
			|| options.Confirm
			|| HasUnrelatedArmorRegistryOptions(options))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				$"{command} 仅接受 --registry-root 与 --json。");
		}
	}

	private static void EnsureArmorRegistryPlanOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.ManagerRoot)
			|| !string.IsNullOrWhiteSpace(options.Library)
			|| !string.IsNullOrWhiteSpace(options.GameData)
			|| !string.IsNullOrWhiteSpace(options.Plan)
			|| options.Confirm
			|| HasUnrelatedArmorRegistryOptions(options))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"armor-registry plan 仅接受规格文件、--registry-root、--output、--overwrite 与 --json。");
		}
	}

	private static void EnsureArmorRegistryValidateOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.ManagerRoot)
			|| !string.IsNullOrWhiteSpace(options.Library)
			|| !string.IsNullOrWhiteSpace(options.GameData)
			|| !string.IsNullOrWhiteSpace(options.Output)
			|| options.Overwrite
			|| options.Confirm
			|| HasUnrelatedArmorRegistryOptions(options))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"armor-registry validate 仅接受 --plan、--registry-root 与 --json。");
		}
	}

	private static void EnsureArmorRegistryApplyOptions(CliGlobalOptions options)
	{
		// `--manager-root` / `--library` / `--game-data` 现在**允许**：
		// 真映射模式要写 `generated_customization_armor_sets.dl_bin`，还得把工作区
		// （`<库>/.hd2modmanager/armor-registry.workspace.json`）与 wardrobe.links 一起更新，
		// 而这三件事都需要知道管理器目录、库目录与游戏 data 目录。
		// 不给的话就退化成"只替换协议文件"（旧行为），在真映射模式下等于什么都没发生。
		if (!string.IsNullOrWhiteSpace(options.Output)
			|| options.Overwrite
			|| HasUnrelatedArmorRegistryOptions(options))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"armor-registry apply 仅接受 --plan、--registry-root、--manager-root、--library、--game-data、--confirm 与 --json。");
		}
	}

	private static bool HasUnrelatedArmorRegistryOptions(CliGlobalOptions options)
		=> !string.IsNullOrWhiteSpace(options.Host)
			|| !string.IsNullOrWhiteSpace(options.AddToProfile)
			|| !string.IsNullOrWhiteSpace(options.File)
			|| !string.IsNullOrWhiteSpace(options.Sections)
			|| options.Position is not null
			|| options.Limit is not null
			|| !string.IsNullOrWhiteSpace(options.Cursor)
			|| options.SetActive
			|| options.WithUnsharedOptions
			|| options.WithEffective
			|| options.OnlyCompetition;

	private static string RequireArmorRegistryPlan(CliGlobalOptions options)
		=> string.IsNullOrWhiteSpace(options.Plan)
			? throw new CliUserException("ArmorRegistryPlanRequired", "请通过 --plan <护甲注册计划.json> 提供计划文件。")
			: options.Plan;

	private static void EnsureNoExplicitOutput(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.File) || !string.IsNullOrWhiteSpace(options.Sections)
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
			throw new CliUserException("CommandOptionNotSupported", "此命令不接受写入确认、导出、宿主、排序或删除范围参数。");
	}

	private static void EnsureNoPlanOrConfirm(CliGlobalOptions options, string command)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
			throw new CliUserException("CommandOptionNotSupported", $"{command} 不接受 --plan、--confirm、--host、--position、--set-active 或 --with-unshared-options。");
	}

	private static void EnsureValidateOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || options.Confirm || !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
			throw new CliUserException("CommandOptionNotSupported", "import validate 仅接受 --plan、--manager-root、--library、--game-data 和 --json。");
	}

	private static void EnsureApplyOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
			throw new CliUserException("CommandOptionNotSupported", "import apply 不接受 --output、--overwrite、--host 或 --position。");
	}

	private static void EnsureBatchImportInspectOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"import batch inspect 仅接受一个或多个来源路径与 --json。 ");
		}
	}

	private static void EnsureBatchImportPlanOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"import batch plan 仅接受一个或多个来源路径、--manager-root、--library、可选 --add-to-profile、--output、--overwrite 与 --json。 ");
		}
	}

	private static void EnsureBatchImportValidateOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"import batch validate 仅接受 --plan、--manager-root、--library 与 --json。 ");
		}
	}

	private static void EnsureBatchImportApplyOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"import batch apply 仅接受 --plan、--manager-root、--library、--confirm 与 --json。 ");
		}
	}

	private static void EnsureDeploymentPlanOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException("CommandOptionNotSupported", "deploy plan 仅接受配置标识、--manager-root、--library、--game-data、--output、--overwrite 与 --json。");
		}
	}

	private static void EnsureDeploymentValidateOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException("CommandOptionNotSupported", "deploy validate 仅接受 --plan、--manager-root、--library、--game-data 与 --json。");
		}
	}

	private static void EnsureDeploymentApplyOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException("CommandOptionNotSupported", "deploy apply 仅接受 --plan、--manager-root、--library、--game-data、--confirm 与 --json。");
		}
	}

	private static void EnsureDeactivationPlanOptions(CliGlobalOptions options)
		=> EnsureDeploymentPlanOptions(options);

	private static void EnsureDeactivationValidateOptions(CliGlobalOptions options)
		=> EnsureDeploymentValidateOptions(options);

	private static void EnsureDeactivationApplyOptions(CliGlobalOptions options)
		=> EnsureDeploymentApplyOptions(options);

	/// <summary>
	/// 家族归拢的 plan 是**只读**的：不接受 --confirm/--plan 这些会让人以为它会写盘的参数。
	/// </summary>
	private static void EnsureLibraryFamilyMergePlanOptions(CliGlobalOptions options)
	{
		if (options.Confirm || !string.IsNullOrWhiteSpace(options.Output) || options.Overwrite
			|| !string.IsNullOrWhiteSpace(options.Plan) || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.GameData) || !string.IsNullOrWhiteSpace(options.RegistryRoot))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"library family-merge plan 是只读检查，仅接受 --manager-root、--library 与 --json。");
		}
	}

	/// <summary>
	/// 家族归拢会**搬库里的文件并重构建**：要求显式 --confirm；不接受无关参数。
	/// </summary>
	private static void EnsureLibraryFamilyMergeApplyOptions(CliGlobalOptions options)
	{
		if (!options.Confirm)
		{
			throw new CliUserException(
				"FamilyMergeConfirmationRequired",
				"library family-merge apply 会把材质包的来源 VPK 搬进模型条目并重构建；"
				+ "请先跑一次 family-merge plan 核对，再显式传入 --confirm。");
		}
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite
			|| !string.IsNullOrWhiteSpace(options.Plan) || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.RegistryRoot))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"library family-merge apply 仅接受 --manager-root、--library、--game-data、--confirm 与 --json。");
		}
	}

	/// <summary>
	/// 折并执行会移动库内文件：要求显式 --confirm；且不接受与它无关的参数。
	/// </summary>
	private static void EnsureLibraryMaterialFoldApplyOptions(CliGlobalOptions options)
	{
		if (!options.Confirm)
		{
			throw new CliUserException(
				"MaterialFoldApplyConfirmationRequired",
				"library material-fold apply 会移动 Mod 库里的文件；请先跑一次 material-fold plan 核对，再显式传入 --confirm。");
		}
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan)
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive
			|| options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData)
			|| !string.IsNullOrWhiteSpace(options.RegistryRoot))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"library material-fold apply 仅接受 --manager-root、--library、--confirm 与 --json。 ");
		}
	}

	/// <summary>折并执行的人话结果。</summary>
	private static string FormatMaterialFoldApply(CliMaterialFoldApplyResult result)
	{
		var lines = new List<string>
		{
			result.Succeeded
				? $"材质折并完成：{result.FoldedHosts} 个宿主、搬了 {result.MovedFiles} 个文件、退役 {result.RetiredNodes} 个材质节点。"
				: $"材质折并未完成：{result.Error}",
		};
		lines.AddRange(result.Notes.Select(note => "  · " + note));
		return string.Join(Environment.NewLine, lines);
	}

	/// <summary>
	/// 折并计划是**只读**的：不接受 --output/--confirm/--plan 等会让人误以为它会写盘的参数。
	/// </summary>
	/// <summary>清理只认 --confirm；不接受跟它无关的参数。</summary>
	private static void EnsureLibraryCleanupOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan)
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive
			|| options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData)
			|| !string.IsNullOrWhiteSpace(options.RegistryRoot))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"library cleanup 仅接受 --manager-root、--library、--confirm 与 --json。 ");
		}
	}

	/// <summary>认领只认 --confirm；不接受跟它无关的参数。</summary>
	private static void EnsureLibraryAdoptOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan)
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive
			|| options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData)
			|| !string.IsNullOrWhiteSpace(options.RegistryRoot))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"library adopt 仅接受 --manager-root、--library、--confirm 与 --json。 ");
		}
	}

	/// <summary>
	/// 认领候选的结论：先数清有几个能收，再逐个列出来，最后把不能收的原因说清楚。
	/// <para>
	/// 不能收的**也要列**：一个真实包被跳过却没有任何痕迹，正是这条命令要修的毛病。
	/// </para>
	/// </summary>
	private static string FormatLibraryAdopt(string libraryRoot, IReadOnlyList<ExternalPackageAdoptionCandidate> candidates)
	{
		var adoptable = candidates.Count(candidate => candidate.IsAdoptable);
		var lines = new List<string> { $"Mod 库：{libraryRoot}" };
		if (candidates.Count == 0)
		{
			lines.Add("没有发现「归档在子目录、尚未进库」的外部包。");
			return string.Join(Environment.NewLine, lines);
		}

		var archive = AdoptedArchiveOf(libraryRoot);		lines.Add($"发现 {candidates.Count} 个外部包，其中 {adoptable} 个可以认领。加 --confirm 才会真的导入（源目录会移到 {archive}，保留 30 天）。");
		foreach (var candidate in candidates)
		{
			var options = candidate.OptionDirectoryNames.Count == 0
				? "（未识别出选项目录）"
				: string.Join("、", candidate.OptionDirectoryNames);
			lines.Add($"  · {candidate.RelativePath}");
			lines.Add($"      {candidate.BasePatchCount} 个归档 / {candidate.FileCount} 个文件；选项：{options}");
			if (!string.IsNullOrWhiteSpace(candidate.ManifestName))
				lines.Add($"      manifest 名称：{candidate.ManifestName}");
			if (candidate.BlockedReason is { Length: > 0 } reason)
				lines.Add($"      ! 不能认领：{reason}");
			lines.AddRange(candidate.Warnings.Select(warning => "      · " + warning));
		}
		return string.Join(Environment.NewLine, lines);
	}

	/// <summary>
	/// 认领副本目录（<c>&lt;库&gt;.adopted</c>）。规则只写在 <see cref="StoragePaths"/> 里一处，
	/// 这里借它算一遍——dry-run 阶段还没构造完整的 StoragePaths。
	/// </summary>
	private static string AdoptedArchiveOf(string libraryRoot)
		=> new StoragePaths(libraryRoot, libraryRoot).AdoptedArchiveDirectory;

	/// <summary>认领执行完的结论：成功的说清搬了哪几个，失败的把原因和「源目录还在」讲明白。</summary>
	private static string FormatLibraryAdoption(string libraryRoot, ExternalPackageAdoptionResult adoption)
	{
		var lines = new List<string> { $"Mod 库：{libraryRoot}" };
		if (adoption.Outcomes.Count == 0)
		{
			lines.Add("没有需要认领的外部包。");
			return string.Join(Environment.NewLine, lines);
		}

		var adopted = adoption.Outcomes.Count(outcome => outcome.Status == ExternalPackageAdoptionStatus.Adopted);
		var queued = adoption.Outcomes.Count(outcome => outcome.Status == ExternalPackageAdoptionStatus.Queued);
		var skipped = adoption.Outcomes.Count(outcome => outcome.Status == ExternalPackageAdoptionStatus.Skipped);
		var failed = adoption.Outcomes.Count(outcome => outcome.Status == ExternalPackageAdoptionStatus.Failed);
		// 「排队」与「跳过」分开报：前者只是没轮到，下次继续；后者是被判据挡下了。
		lines.Add($"认领完成：导入 {adopted} 个，排队 {queued} 个，跳过 {skipped} 个，失败 {failed} 个。");
		foreach (var note in adoption.Notes)
			lines.Add($"  · {note}");
		foreach (var outcome in adoption.Outcomes)
		{
			var mark = outcome.Status switch
			{
				ExternalPackageAdoptionStatus.Adopted => "+",
				ExternalPackageAdoptionStatus.Queued => "…",
				ExternalPackageAdoptionStatus.Skipped => "-",
				_ => "!",
			};
			lines.Add($"  {mark} {outcome.RelativePath}");
			if (outcome.NodeIds.Count != 0)
				lines.Add($"      {outcome.NodeIds.Count} 个节点");
			if (!string.IsNullOrWhiteSpace(outcome.Detail))
				lines.Add($"      {outcome.Detail}");
		}
		return string.Join(Environment.NewLine, lines);
	}

	private static string FormatLibraryCleanup(CliLibraryCleanupResult result, int residualFoldersRemoved)
	{
		var megabytes = result.Bytes / (1024.0 * 1024.0);
		if (result.Items == 0)
			return "库里没有可回收的备份目录。";
		var lines = new List<string>
		{
			result.Applied
				? $"已删除 {result.Items} 项备份目录，回收 {megabytes:F1} MB。"
				: $"可回收 {result.Items} 项、{megabytes:F1} MB。加 --confirm 才会真的删除。",
		};
		lines.AddRange(result.Entries.Select(entry => $"  · {entry.RelativePath}（{entry.Bytes / (1024.0 * 1024.0):F1} MB）"));
		lines.AddRange(result.Failures.Select(failure => "  ! " + failure));
		if (residualFoldersRemoved > 0)
			lines.Add($"另外清掉了 {residualFoldersRemoved} 个未被库引用的空文件夹（折并/删除之后的空壳）。");
		return string.Join(Environment.NewLine, lines);
	}

	/// <summary>医生的结论：先事实、再问题、再下一步。</summary>
	private static string FormatDoctor(CliDoctorReport report)
	{
		var lines = new List<string>
		{
			$"管理器：{report.ManagerRoot ?? "(未确定)"}",
			$"Mod 库：{report.LibraryRoot ?? "(未确定)"}",
			$"游戏数据：{report.GameDataRoot ?? "(未确定)"}",
			$"护甲注册表：{report.RegistryRoot ?? "(未确定)"}",
			report.LibraryLoaded
				? $"库里有 {report.NodeCount} 个 Mod；文件夹缺失 {report.MissingDirectoryCount} 个；无载荷 {report.ModWithoutPayloadCount} 个。"
				: "库没能加载（见下面的问题）。",
			$"游戏数据索引：{report.GameDataIndexState}（{(report.GameDataIndexReady ? "可用" : "不可用")}）。",
			report.ReclaimableItems == 0
				? "没有可回收的中间产物。"
				: $"可回收：{report.ReclaimableItems} 项、{report.ReclaimableBytes / (1024.0 * 1024.0):F1} MB。",
		};
		if (report.Issues.Count == 0)
		{
			lines.Add("没有发现问题。");
		}
		else
		{
			lines.Add(string.Empty);
			foreach (var issue in report.Issues)
			{
				lines.Add($"[{issue.Severity}] {issue.Code}：{issue.Observed}");
				if (issue.Fix is not null) lines.Add($"      → {issue.Fix}");
			}
		}
		return string.Join(Environment.NewLine, lines);
	}

	/// <summary>改设置会写管理器目录里的文件，所以要求 --confirm。</summary>
	private static void EnsureSettingsSetOptions(CliGlobalOptions options)
	{
		if (!options.Confirm)
		{
			throw new CliUserException(
				"SettingsSetConfirmationRequired",
				"settings set 会改写管理器设置；请显式传入 --confirm。");
		}
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan)
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive
			|| options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData)
			|| !string.IsNullOrWhiteSpace(options.RegistryRoot))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"settings set 仅接受 --manager-root、--confirm 与 --json。 ");
		}
	}

	/// <summary>修复命令要求 --confirm：它写的是库快照本身。</summary>
	/// <param name="requireConfirm">
	/// <c>true</c> = 这条命令**一定**会写盘，必须显式同意。
	/// <c>false</c> = 不带 <c>--confirm</c> 时是**预演**（默认不写），带才写。
	/// </param>
	private static void EnsureRepairOptions(CliGlobalOptions options, string commandName, bool requireConfirm = true)
	{
		if (requireConfirm && !options.Confirm)
		{
			throw new CliUserException(
				"RepairConfirmationRequired",
				$"{commandName} 会重写库快照；请显式传入 --confirm。");
		}
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan)
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive
			|| options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.RegistryRoot))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				$"{commandName} 仅接受 --manager-root、--library、--confirm 与 --json。 ");
		}
	}

	/// <summary>复制会新建一个 Mod 目录，所以要求 --confirm。</summary>
	private static void EnsureModCloneOptions(CliGlobalOptions options)
	{
		if (!options.Confirm)
		{
			throw new CliUserException(
				"ModCloneConfirmationRequired",
				"mod clone 会在库里新建一个副本目录并重新转换；请显式传入 --confirm。");
		}
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan)
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive
			|| options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.RegistryRoot))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"mod clone 仅接受 --manager-root、--library、--game-data、--confirm 与 --json。 ");
		}
	}

	private static string FormatModClone(CliModCloneResult clone)
	{
		if (!clone.Ok) return $"复制失败：{clone.Error}";
		var lines = new List<string>
		{
			$"已复制成「{clone.CloneName}」，命名空间 {clone.IdNamespace}。",
			$"目录：{clone.CloneDirectory}",
		};
		lines.AddRange(clone.Notes.Select(note => "  · " + note));
		lines.Add("两套外观的材质 id 不同，可以同时部署。未自动部署。");
		return string.Join(Environment.NewLine, lines);
	}

	/// <summary>重构建会重写这个 Mod 的产物，所以要求 --confirm。</summary>
	private static void EnsureModRebuildOptions(CliGlobalOptions options)
	{
		if (!options.Confirm)
		{
			throw new CliUserException(
				"ModRebuildConfirmationRequired",
				"mod rebuild 会用这个 Mod 自己的来源 VPK 重新转换并替换现有产物；请显式传入 --confirm。");
		}
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan)
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive
			|| options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.RegistryRoot))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"mod rebuild 仅接受 --manager-root、--library、--game-data、--confirm 与 --json。 ");
		}
	}

	private static string FormatModRebuild(VpkRebuildOutcome outcome)
	{
		if (!outcome.Ok) return $"重构建失败：{outcome.Error}";
		var lines = new List<string>
		{
			$"重构建完成：{outcome.Units} 个 Unit、{outcome.Materials} 个材质"
			+ (outcome.Rekeyed ? "，已按 wardrobe.json 重新换甲。" : "，没有换甲。"),
		};
		if (outcome.BackupDirectory is not null)
			lines.Add($"旧产物已备份到：{outcome.BackupDirectory}");
		lines.AddRange(outcome.Notes.Select(note => "  · " + note));
		// 下一步得写出来。以前只有一句「未自动部署」，agent 与人都得再猜一遍该敲什么。
		lines.Add("未自动部署。下一步：");
		lines.Add("  · 让游戏用上新产物：hd2mod deploy plan active --manager-root <管理器目录> --game-data <游戏 data 目录> "
			+ "→ validate → apply --confirm；或在管理器里点「部署」。");
		lines.Add("  · 只换了外观、要立刻在游戏里确认：部署后重进游戏（真映射模式还要重启）。");
		return string.Join(Environment.NewLine, lines);
	}

	/// <summary>材质选择会重写生效层，所以要求 --confirm；不接受与它无关的参数。</summary>
	private static void EnsureMaterialSetOptions(CliGlobalOptions options, string commandName)
	{
		if (!options.Confirm)
		{
			throw new CliUserException(
				"MaterialSetConfirmationRequired",
				$"{commandName} 会重写这个 Mod 的生效层；请显式传入 --confirm。");
		}
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan)
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive
			|| options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData)
			|| !string.IsNullOrWhiteSpace(options.RegistryRoot))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				$"{commandName} 仅接受 --manager-root、--library、--confirm 与 --json。 ");
		}
	}

	/// <summary>材质选择的人话结果。</summary>
	private static string FormatMaterialSelection(CliMaterialSelection.Result result)
	{
		if (!result.Succeeded) return $"材质未切换：{result.Error}";
		var enabled = result.EnabledPatchFileNames.Count == 0
			? "（未启用任何材质）"
			: string.Join("、", result.EnabledPatchFileNames);
		var lines = new List<string>
		{
			$"已启用材质：{enabled}",
			$"生效层已重写：{result.WrittenFiles.Count} 个文件。未自动部署。",
		};
		lines.AddRange(result.Notes.Select(note => "  · " + note));
		return string.Join(Environment.NewLine, lines);
	}

	private static void EnsureLibraryMaterialFoldPlanOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.GameData) || !string.IsNullOrWhiteSpace(options.RegistryRoot))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"library material-fold plan 是只读检查，仅接受 --manager-root、--library 与 --json。 ");
		}
	}

	private static void EnsureLibrarySyncInspectOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"library sync inspect 仅接受 --manager-root、--library 与 --json。 ");
		}
	}

	private static void EnsureLibrarySyncPlanOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"library sync plan 仅接受 --manager-root、--library、--output、--overwrite 与 --json。 ");
		}
	}

	private static void EnsureLibrarySyncValidateOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"library sync validate 仅接受 --plan、--manager-root、--library 与 --json。 ");
		}
	}

	private static void EnsureLibrarySyncApplyOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"library sync apply 仅接受 --plan、--manager-root、--library、--confirm 与 --json。 ");
		}
	}











	private static void EnsurePatchRepackagingInspectOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"patch repackage inspect 仅接受 Mod 标识、--library/--manager-root 与 --json。 ");
		}
	}

	private static void EnsurePatchRepackagingPlanOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"patch repackage plan 仅接受 Mod 标识、--library/--manager-root、--output、--overwrite 与 --json。 ");
		}
	}

	private static void EnsurePatchRepackagingValidateOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"patch repackage validate 仅接受 --plan、--library/--manager-root 与 --json。 ");
		}
	}

	private static void EnsurePatchRepackagingApplyOptions(CliGlobalOptions options)
	{
		if (options.Overwrite || !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"patch repackage apply 仅接受 --plan、--library/--manager-root、--output、--confirm 与 --json。输出必须是一个新的目录。 ");
		}
	}

	private static void EnsureHelmetMergeInspectOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"equipment helmet-merge inspect 仅接受 Mod 标识、--manager-root、--library、--game-data 与 --json。 ");
		}
	}

	private static void EnsureHelmetMergePlanOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"equipment helmet-merge plan 仅接受 Mod 标识、--manager-root、--library、--game-data、--output、--overwrite 与 --json。 ");
		}
	}

	private static void EnsureHelmetMergeValidateOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"equipment helmet-merge validate 仅接受 --plan、--manager-root、--library、--game-data 与 --json。 ");
		}
	}

	private static void EnsureHelmetMergeApplyOptions(CliGlobalOptions options)
	{
		if (options.Overwrite || !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"equipment helmet-merge apply 仅接受 --plan、--manager-root、--library、--game-data、--output、--confirm 与 --json。输出必须是一个新的库外且游戏目录外的目录。 ");
		}
	}

	private static void EnsureArmorNormalizeInspectOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
			throw new CliUserException("CommandOptionNotSupported", "equipment armor-normalize inspect 仅接受 Mod 标识、--manager-root、--library、--game-data 与 --json。 ");
	}
	private static void EnsureArmorNormalizePlanOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
			throw new CliUserException("CommandOptionNotSupported", "equipment armor-normalize plan 仅接受 Mod 标识、--manager-root、--library、--game-data、--output、--overwrite 与 --json。 ");
	}
	private static void EnsureArmorNormalizeValidateOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || options.Confirm || !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
			throw new CliUserException("CommandOptionNotSupported", "equipment armor-normalize validate 仅接受 --plan、--manager-root、--library、--game-data 与 --json。 ");
	}
	private static void EnsureArmorNormalizeApplyOptions(CliGlobalOptions options)
	{
		if (options.Overwrite || !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
			throw new CliUserException("CommandOptionNotSupported", "equipment armor-normalize apply 仅接受 --plan、--manager-root、--library、--game-data、--output、--confirm 与 --json。 ");
	}

	private static void EnsureCrossArmorInspectOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"equipment cross-armor inspect 仅接受 Mod 标识、--manager-root、--library、--game-data 与 --json。 ");
		}
	}

	private static void EnsureCrossArmorPlanOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"equipment cross-armor plan 仅接受 Mod 标识、--manager-root、--library、--game-data、--output、--overwrite 与 --json。来源/目标/手工映射在导出的 request 中审阅与编辑。 ");
		}
	}

	private static void EnsureCrossArmorValidateOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"equipment cross-armor validate 仅接受 --plan、--manager-root、--library、--game-data 与 --json。 ");
		}
	}

	private static void EnsureCrossArmorApplyOptions(CliGlobalOptions options)
	{
		if (options.Overwrite || !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"equipment cross-armor apply 仅接受 --plan、--manager-root、--library、--game-data、--output、--confirm 与 --json。输出必须是一个新的库外且游戏目录外的目录。 ");
		}
	}








	private static void EnsureModExportPlanOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"mod export plan 仅接受根 Mod 标识、--manager-root、--library、--output、--overwrite 与 --json。 ");
		}
	}

	private static void EnsureModExportValidateOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"mod export validate 仅接受 --plan、--manager-root、--library 与 --json。 ");
		}
	}

	private static void EnsureModExportApplyOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"mod export apply 仅接受 --plan、--manager-root、--library、--output、--overwrite、--confirm 与 --json。 ");
		}
	}

	private static async Task<int> DispatchGameDataExtractAsync(CliInvocation invocation, string[] command)
	{
		var subcommand = command.Length >= 3 ? command[2] : string.Empty;
		switch (subcommand)
		{
			case "list":
			{
				if (command.Length > 5)
					throw new CliUserException("InvalidArguments", "gamedata extract list [<类型名|0x哈希|all>] [<归档ID>] [--limit <1-500>] [--cursor <cursor>] --json");
				EnsureGameDataExtractReadOptions(invocation.Options, "gamedata extract list", allowPaging: true);
				var typeSpec = command.Length >= 4 ? invocation.Command[3] : null;
				var archiveId = command.Length == 5 ? invocation.Command[4] : null;
				var inspection = await CliGameDataExtraction.ListAsync(CliWorkspace.Open(invocation.Options), typeSpec, archiveId).ConfigureAwait(false);
				Emit(invocation.Options,
					new { ok = inspection.IsReady, extraction = CreateGameDataExtractListProjection(inspection, invocation.Options) },
					() => FormatGameDataExtractList(inspection));
				return inspection.IsReady ? 0 : 2;
			}
			case "show":
			{
				if (command.Length is < 5 or > 6)
					throw new CliUserException("InvalidArguments", "gamedata extract show <TypeID十六进制> <FileID十六进制> [<归档ID>] --json");
				EnsureGameDataExtractReadOptions(invocation.Options, "gamedata extract show");
				var key = CliGameDataInspection.ParseAssetKeyPair(invocation.Command[3], invocation.Command[4]);
				var archiveId = command.Length == 6 ? invocation.Command[5] : null;
				var inspection = await CliGameDataExtraction.ShowAsync(CliWorkspace.Open(invocation.Options), key, archiveId).ConfigureAwait(false);
				Emit(invocation.Options,
					new { ok = inspection.IsReady, asset = CreateGameDataExtractAssetProjection(inspection) },
					() => FormatGameDataExtractAsset(inspection));
				return inspection.IsReady ? 0 : 2;
			}
			case "asset":
			{
				if (command.Length is < 5 or > 6)
					throw new CliUserException("InvalidArguments", "gamedata extract asset <TypeID十六进制> <FileID十六进制> [<归档ID>] --output <输出目录> [--overwrite] --json");
				EnsureGameDataExtractWriteOptions(invocation.Options, "gamedata extract asset");
				var output = RequireOutput(invocation.Options, "gamedata extract asset");
				var key = CliGameDataInspection.ParseAssetKeyPair(invocation.Command[3], invocation.Command[4]);
				var archiveId = command.Length == 6 ? invocation.Command[5] : null;
				var inspection = await CliGameDataExtraction.ExtractAssetAsync(
					CliWorkspace.Open(invocation.Options), key, archiveId, output, invocation.Options.Overwrite).ConfigureAwait(false);
				Emit(invocation.Options,
					new { ok = inspection.IsReady, asset = CreateGameDataExtractAssetProjection(inspection) },
					() => FormatGameDataExtractAsset(inspection));
				return inspection.IsReady ? 0 : 2;
			}
			case "archive":
			{
				if (command.Length != 4)
					throw new CliUserException("InvalidArguments", "gamedata extract archive <归档ID> --output <输出目录> [--overwrite] --json");
				EnsureGameDataExtractWriteOptions(invocation.Options, "gamedata extract archive");
				var output = RequireOutput(invocation.Options, "gamedata extract archive");
				var inspection = await CliGameDataExtraction.ExtractArchiveAsync(
					CliWorkspace.Open(invocation.Options), invocation.Command[3], output, invocation.Options.Overwrite).ConfigureAwait(false);
				Emit(invocation.Options,
					new { ok = inspection.IsReady, archive = CreateGameDataExtractArchiveProjection(inspection) },
					() => FormatGameDataExtractArchive(inspection));
				return inspection.IsReady ? 0 : 2;
			}
			default:
				throw new CliUserException("InvalidArguments", "gamedata extract 支持 list、show、asset、archive 四个子命令；详见 hd2mod help。");
		}
	}

	private static void EnsureGameDataExtractReadOptions(CliGlobalOptions options, string command, bool allowPaging = false)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.ManagerRoot) || !string.IsNullOrWhiteSpace(options.Library))
		{
			throw new CliUserException("CommandOptionNotSupported",
				$"{command} 只读，仅接受位置参数、--game-data 与 --json。 ");
		}
		if (!allowPaging && (options.Limit is not null || !string.IsNullOrWhiteSpace(options.Cursor)))
			throw new CliUserException("CommandOptionNotSupported", $"{command} 不接受 --limit 或 --cursor。 ");
		if (options.WithEffective)
			throw new CliUserException("CommandOptionNotSupported", $"{command} 不接受 --with-effective。 ");
		if (options.OnlyCompetition)
			throw new CliUserException("CommandOptionNotSupported", $"{command} 不接受 --only-competition。 ");
	}

	private static void EnsureGameDataExtractWriteOptions(CliGlobalOptions options, string command)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.ManagerRoot) || !string.IsNullOrWhiteSpace(options.Library)
			|| options.Limit is not null || !string.IsNullOrWhiteSpace(options.Cursor) || options.WithEffective || options.OnlyCompetition)
		{
			throw new CliUserException("CommandOptionNotSupported",
				$"{command} 仅接受位置参数、--game-data、--output、--overwrite 与 --json。 ");
		}
	}

	private static void EnsureGameDataReadOnlyOptions(
		CliGlobalOptions options,
		string command,
		bool allowPaging = false,
		bool allowWithEffective = false,
		bool allowOnlyCompetition = false)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				$"{command} 仅接受位置参数、--manager-root、可选 --library、--game-data 与 --json。 ");
		}
		if (!allowPaging && (options.Limit is not null || !string.IsNullOrWhiteSpace(options.Cursor)))
			throw new CliUserException("CommandOptionNotSupported", $"{command} 不接受 --limit 或 --cursor。 ");
		if (!allowWithEffective && options.WithEffective)
			throw new CliUserException("CommandOptionNotSupported", $"{command} 不接受 --with-effective。 ");
		if (!allowOnlyCompetition && options.OnlyCompetition)
			throw new CliUserException("CommandOptionNotSupported", $"{command} 不接受 --only-competition。 ");
	}

	private static void EnsureGameDataIndexInspectOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| options.Limit is not null || !string.IsNullOrWhiteSpace(options.Cursor) || options.WithEffective || options.OnlyCompetition)
		{
			throw new CliUserException("CommandOptionNotSupported", "gamedata index inspect 仅接受 --manager-root、可选 --library、--game-data 与 --json。 ");
		}
	}

	private static void EnsureGameDataIndexPlanOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| options.Limit is not null || !string.IsNullOrWhiteSpace(options.Cursor) || options.WithEffective || options.OnlyCompetition)
		{
			throw new CliUserException("CommandOptionNotSupported", "gamedata index plan 仅接受 rebuild、units-all 或 units-missing、--manager-root、可选 --library、--game-data、--output、--overwrite 与 --json。 ");
		}
	}

	private static void EnsureGameDataIndexValidateOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| options.Limit is not null || !string.IsNullOrWhiteSpace(options.Cursor) || options.WithEffective || options.OnlyCompetition)
		{
			throw new CliUserException("CommandOptionNotSupported", "gamedata index validate 仅接受 --plan、--manager-root、可选 --library、--game-data 与 --json。 ");
		}
	}

	private static void EnsureGameDataIndexApplyOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| options.Limit is not null || !string.IsNullOrWhiteSpace(options.Cursor) || options.WithEffective || options.OnlyCompetition)
		{
			throw new CliUserException("CommandOptionNotSupported", "gamedata index apply 仅接受 --plan、--manager-root、可选 --library、--game-data、--confirm 与 --json。 ");
		}
	}

	private static void EnsureAssetMetadataInspectOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.Library) || !string.IsNullOrWhiteSpace(options.GameData)
			|| options.Limit is not null || !string.IsNullOrWhiteSpace(options.Cursor) || options.WithEffective || options.OnlyCompetition)
		{
			throw new CliUserException("CommandOptionNotSupported", "assets metadata inspect 仅接受 --manager-root 与 --json。 ");
		}
	}

	private static void EnsureAssetMetadataPlanOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.Library) || !string.IsNullOrWhiteSpace(options.GameData)
			|| options.Limit is not null || !string.IsNullOrWhiteSpace(options.Cursor) || options.WithEffective || options.OnlyCompetition)
		{
			throw new CliUserException("CommandOptionNotSupported", "assets metadata plan 仅接受可选在线资产索引源、--manager-root、--output、--overwrite 与 --json。 ");
		}
	}

	private static void EnsureAssetMetadataValidateOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.Library) || !string.IsNullOrWhiteSpace(options.GameData)
			|| options.Limit is not null || !string.IsNullOrWhiteSpace(options.Cursor) || options.WithEffective || options.OnlyCompetition)
		{
			throw new CliUserException("CommandOptionNotSupported", "assets metadata validate 仅接受 --plan、--manager-root 与 --json。 ");
		}
	}

	private static void EnsureAssetMetadataApplyOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.Library) || !string.IsNullOrWhiteSpace(options.GameData)
			|| options.Limit is not null || !string.IsNullOrWhiteSpace(options.Cursor) || options.WithEffective || options.OnlyCompetition)
		{
			throw new CliUserException("CommandOptionNotSupported", "assets metadata apply 仅接受 --plan、--manager-root、--confirm 与 --json。 ");
		}
	}

	private static void EnsureSameKeyInspectOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"patch repair inspect 仅接受 Mod、可选 Patch 文件名、--manager-root、--library、--game-data 与 --json。 ");
		}
	}

	private static void EnsureBatchPatchRepairInspectOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"patch repair batch inspect 仅接受可选 Mod 标识、--manager-root、--library、--game-data 与 --json。省略 Mod 时检查整个库。 ");
		}
	}

	private static void EnsureBatchPatchRepairPlanOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"patch repair batch plan 仅接受可选 Mod 标识、--manager-root、--library、--game-data、--output、--overwrite 与 --json。省略 Mod 时冻结整个库。 ");
		}
	}

	private static void EnsureBatchPatchRepairValidateOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"patch repair batch validate 仅接受 --plan、--manager-root、--library、--game-data 与 --json。 ");
		}
	}

	private static void EnsureBatchPatchRepairApplyOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"patch repair batch apply 仅接受 --plan、--manager-root、--library、--game-data、--confirm 与 --json。它会原地替换计划中选中的 Mod Patch。 ");
		}
	}

	private static void EnsureSameKeyPlanOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"patch repair plan 仅接受 Mod、Patch 文件名、--manager-root、--library、--game-data、--output、--overwrite 与 --json。 ");
		}
	}

	private static void EnsureSameKeyValidateOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"patch repair validate 仅接受 --plan、--manager-root、--library、--game-data 与 --json。 ");
		}
	}

	private static void EnsureSameKeyApplyOptions(CliGlobalOptions options)
	{
		if (options.Overwrite || !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"patch repair apply 仅接受 --plan、--manager-root、--library、--game-data、--output、--confirm 与 --json。输出必须是一个新的目录。 ");
		}
	}

	private static void EnsureMetadataMutationOptions(CliGlobalOptions options, string command)
	{
		EnsureMutationBoundary(options, command);
		if (!string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
			throw new CliUserException("CommandOptionNotSupported", $"{command} 不接受 --host、--position、--set-active 或 --with-unshared-options。");
	}

	private static void EnsureLogicalModCreateOptions(CliGlobalOptions options)
	{
		EnsureMutationBoundary(options, "mod create");
		if (!string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
			throw new CliUserException("CommandOptionNotSupported", "mod create 不接受 --host、--position、--set-active 或 --with-unshared-options。");
	}

	private static void EnsureRelationshipMutationOptions(CliGlobalOptions options, string command)
	{
		EnsureMutationBoundary(options, command);
		_ = RequireHost(options);
		if (options.Position is not null || options.SetActive || options.WithUnsharedOptions)
			throw new CliUserException("CommandOptionNotSupported", $"{command} 不接受 --position、--set-active 或 --with-unshared-options。");
	}

	private static void EnsureModAnalyzeOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"mod analyze 仅接受 Mod 标识、--manager-root/--library 与 --json；它直接只读扫描 Patch，不会写缓存、SQLite、Mod 库或 GameData。 ");
		}
	}

	private static void EnsureModExternalInspectOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"mod external inspect 仅接受 Mod 标识、--manager-root/--library 与 --json；它直接只读扫描受支持的外部组件，不会写缓存、SQLite、Mod 库或 GameData。 ");
		}
	}

	private static void EnsureModImageShowOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"mod image show 仅接受 Mod 标识、--library/--manager-root 与 --json。 ");
		}
	}

	private static void EnsureOptionMutationOptions(CliGlobalOptions options, string command, bool requirePosition)
	{
		EnsureMutationBoundary(options, command);
		_ = RequireHost(options);
		if (requirePosition && options.Position is null)
			throw new CliUserException("OptionPositionRequired", $"{command} 必须提供 --position <从 1 开始的插入槽位>。末尾位置为直属选项数量 + 1。");
		if (!requirePosition && options.Position is not null)
			throw new CliUserException("CommandOptionNotSupported", $"{command} 不接受 --position。");
		if (options.SetActive || options.WithUnsharedOptions)
			throw new CliUserException("CommandOptionNotSupported", $"{command} 不接受 --set-active 或 --with-unshared-options。");
	}

	private static void EnsureOptionShowOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"option show 仅接受选项标识、--library/--manager-root 与 --json。 ");
		}
	}

	private static void EnsureOptionAllHostsMutationOptions(CliGlobalOptions options, string command)
	{
		EnsureMutationBoundary(options, command);
		if (!string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				$"{command} 只作用于该选项的全部已验证直属主体；不接受 --host、--position、--set-active 或 --with-unshared-options。 ");
		}
	}

	private static void EnsureProfileMutationOptions(
		CliGlobalOptions options,
		string command,
		bool allowPosition = false,
		bool allowSetActive = false)
	{
		EnsureMutationBoundary(options, command);
		if (!string.IsNullOrWhiteSpace(options.Host))
			throw new CliUserException("CommandOptionNotSupported", $"{command} 不接受 --host。");
		if (!allowPosition && options.Position is not null)
			throw new CliUserException("CommandOptionNotSupported", $"{command} 不接受 --position。");
		if (!allowSetActive && options.SetActive)
			throw new CliUserException("CommandOptionNotSupported", $"{command} 不接受 --set-active。");
		if (options.WithUnsharedOptions)
			throw new CliUserException("CommandOptionNotSupported", $"{command} 不接受 --with-unshared-options。");
	}

	private static void EnsureProfileAlignExportOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"profile align export 仅接受 Profile 标识、--manager-root/--library、--output、--overwrite 与 --json。 ");
		}
	}

	private static void EnsureProfileAlignInspectOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"profile align inspect 仅接受规格文件、--manager-root、--library 与 --json。 ");
		}
	}

	private static void EnsureProfileAlignPlanOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"profile align plan 仅接受规格文件、--manager-root、--library、--output、--overwrite 与 --json。 ");
		}
	}

	private static void EnsureProfileAlignValidateOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"profile align validate 仅接受 --plan、--manager-root、--library 与 --json。 ");
		}
	}

	private static void EnsureProfileAlignApplyOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"profile align apply 仅接受 --plan、--manager-root、--library、--confirm 与 --json。 ");
		}
	}

	private static void EnsureDeletionPreviewOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan)
			|| options.Confirm || !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive
			|| !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"mod delete preview 仅接受 Mod 标识、--library/--manager-root、--with-unshared-options 与 --json。");
		}
	}

	private static void EnsureDeletionMutationOptions(CliGlobalOptions options)
	{
		EnsureMutationBoundary(options, "mod delete");
		if (!string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive)
			throw new CliUserException("CommandOptionNotSupported", "mod delete 不接受 --host、--position 或 --set-active。");
	}

	private static void EnsureModDeletionPlanOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"mod delete plan 仅接受 Mod 标识、--manager-root、--library、--with-unshared-options、--output、--overwrite 与 --json。 ");
		}
	}

	private static void EnsureModDeletionValidateOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"mod delete validate 仅接受 --plan、--manager-root、--library 与 --json。删除范围已固定在计划中。 ");
		}
	}

	private static void EnsureModDeletionApplyOptions(CliGlobalOptions options)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions || !string.IsNullOrWhiteSpace(options.GameData))
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				"mod delete apply 仅接受 --plan、--manager-root、--library、--confirm 与 --json。删除范围已固定在计划中。 ");
		}
	}

	private static void EnsureMutationBoundary(CliGlobalOptions options, string command)
	{
		if (!options.Confirm)
			throw new CliUserException("MutationConfirmationRequired", $"{command} 会写入 Mod 库；请在人工确认后显式传入 --confirm。");
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan))
			throw new CliUserException("CommandOptionNotSupported", $"{command} 不接受 --output、--overwrite 或 --plan。");
		if (!string.IsNullOrWhiteSpace(options.GameData))
			throw new CliUserException("CommandOptionNotSupported", $"{command} 不读取或修改 GameData，不接受 --game-data。");
	}

	private static string RequireHost(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Host))
			throw new CliUserException("OptionHostRequired", "选项操作必须显式提供 --host <主体 Mod GUID 或唯一前缀>。");
		return options.Host;
	}




	private static async ValueTask<T> ExecuteMutationAsync<T>(
		CliGlobalOptions options,
		Func<CliLibraryWriteSession, ValueTask<T>> mutation)
	{
		ArgumentNullException.ThrowIfNull(mutation);
		try
		{
			var workspace = CliWorkspace.Open(options);
			await using var session = await CliWriteTargetGuard.AcquireSessionAsync(workspace).ConfigureAwait(false);
			return await mutation(session).ConfigureAwait(false);
		}
		catch (CliUserException) { throw; }
		catch (ModRelationshipMutationException exception)
		{
			throw new CliUserException($"ModRelationship{exception.Failure}", exception.Message);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or DirectoryNotFoundException or FileNotFoundException)
		{
			throw new CliUserException("LibraryMutationFailed", $"Mod 库修改未完成：{exception.Message}");
		}
	}

	private static async ValueTask<CliImportProfileTarget?> ResolveImportProfileTargetAsync(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.AddToProfile)) return null;
		var workspace = CliWorkspace.Open(options);
		if (string.IsNullOrWhiteSpace(workspace.ManagerRoot))
		{
			throw new CliUserException(
				"ImportProfileManagerRootRequired",
				"import plan 使用 --add-to-profile 时需要 --manager-root <管理器目录>，以固定可写入的 Mod 库与配置文件。 ");
		}
		var state = await workspace.LoadLibraryAsync().ConfigureAwait(false);
		var selector = options.AddToProfile.Trim();
		Profile profile;
		if (string.Equals(selector, "active", StringComparison.OrdinalIgnoreCase))
		{
			if (state.Snapshot.ActiveProfileId is not { } activeProfileId
				|| state.Snapshot.Profiles.FirstOrDefault(item => item.Id == activeProfileId) is not { } activeProfile)
			{
				throw new CliUserException(
					"ImportActiveProfileMissing",
					"--add-to-profile active 需要当前存在活动配置文件；请先显式创建或选择一个 Profile。 ");
			}
			profile = activeProfile;
		}
		else
		{
			profile = CliProjections.ResolveProfile(state.Snapshot.Profiles, state.Snapshot.ActiveProfileId, selector);
		}

		return new CliImportProfileTarget(
			CliProjections.FormatId(profile.Id),
			profile.Name,
			profile.Revision,
			Path.GetFullPath(workspace.LibraryRoot ?? throw new InvalidOperationException("导入目标配置缺少 Mod 库路径。")));
	}

	private static IReadOnlyList<ModNodeId> GetImportedNodeIds(ModImportExecutionResult import)
		=> import.ImportedNodeIds.Count != 0 ? import.ImportedNodeIds : import.AddedNodeIds;

	private static string RequireOutput(CliGlobalOptions options, string command)
	{
		if (string.IsNullOrWhiteSpace(options.Output))
			throw new CliUserException("OutputRequired", $"{command} 必须显式提供 --output <文件路径>。");
		return options.Output;
	}

	// --- 底座命令（Patch 原语 / 装备权威表）的选项校验与格式化 ---------------

	private static void EnsurePatchPrimitiveReadOptions(CliGlobalOptions options, string command)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.Header) || !string.IsNullOrWhiteSpace(options.Keys)
			|| !string.IsNullOrWhiteSpace(options.AddKeys) || !string.IsNullOrWhiteSpace(options.RemoveKeys)
			|| options.Picks.Count != 0)
		{
			throw new CliUserException("CommandOptionNotSupported", $"{command} 是只读命令，仅接受 <patch 路径> 与 --json。");
		}
	}

	// unit 只读命令：接受 --keys（定位 unit）与 --json，其余写参数一律拒绝。
	private static void EnsureUnitReadOptions(CliGlobalOptions options, string command)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.Header) || !string.IsNullOrWhiteSpace(options.ArchiveId) || !string.IsNullOrWhiteSpace(options.Kind)
			|| !string.IsNullOrWhiteSpace(options.AddKeys) || !string.IsNullOrWhiteSpace(options.RemoveKeys)
			|| options.Picks.Count != 0)
		{
			throw new CliUserException("CommandOptionNotSupported", $"{command} 是只读命令，仅接受 <patch 路径>、--keys 与 --json。");
		}
	}

	private static void EnsurePatchPrimitiveExportOptions(CliGlobalOptions options, string command)
	{
		if (!string.IsNullOrWhiteSpace(options.Plan) || options.Confirm || !string.IsNullOrWhiteSpace(options.Host)
			|| options.Position is not null || options.SetActive || options.WithUnsharedOptions)
		{
			throw new CliUserException(
				"CommandOptionNotSupported",
				$"{command} 是纯转换命令：只接受来源路径、--output、--overwrite、--keys/--header/--pick 与 --json；它不写 Mod 库，因此不接受 --plan、--confirm 或 --host。 ");
		}
	}

	private static void EnsureEquipmentFactsOptions(CliGlobalOptions options, string command)
	{
		if (!string.IsNullOrWhiteSpace(options.Output) || options.Overwrite || !string.IsNullOrWhiteSpace(options.Plan) || options.Confirm
			|| !string.IsNullOrWhiteSpace(options.Host) || options.Position is not null || options.SetActive || options.WithUnsharedOptions
			|| !string.IsNullOrWhiteSpace(options.Keys) || !string.IsNullOrWhiteSpace(options.Header)
			|| !string.IsNullOrWhiteSpace(options.AddKeys) || !string.IsNullOrWhiteSpace(options.RemoveKeys) || options.Picks.Count != 0)
		{
			throw new CliUserException("CommandOptionNotSupported", $"{command} 是只读命令，仅接受 --game-data、--kind、--archive-id 与 --json。");
		}
	}

	private static IReadOnlyList<HD2ModAdaptation.PatchReconstruction.PatchSubsetSelection> ResolveComposeSelections(IReadOnlyList<string> picks, string command)
	{		if (picks.Count == 0)
			throw new CliUserException("PatchComposeSelectionRequired", $"{command} 需要至少一个 --pick <patch.toc> <0xtypeid> <0xfileid>（可重复，允许多来源）。");
		if (picks.Count % 3 != 0)
			throw new CliUserException("PatchComposeSelectionInvalid", $"{command} 的每个 --pick 必须是三个值：<patch.toc> <0xtypeid> <0xfileid>。");
		var selections = new List<HD2ModAdaptation.PatchReconstruction.PatchSubsetSelection>(picks.Count / 3);
		for (var index = 0; index < picks.Count; index += 3)
		{
			var tocPath = CliPatchPrimitives.RequireExistingPatchToc(picks[index], command);
			var key = CliPatchPrimitives.ParseAssetKey(picks[index + 1], picks[index + 2]);
			selections.Add(new HD2ModAdaptation.PatchReconstruction.PatchSubsetSelection(tocPath, key));
		}
		return selections;
	}

	private static object ProjectPatchEntry(HD2ModAdaptation.PatchReconstruction.PatchTocEntry entry)
		=> new
		{
			typeId = $"0x{entry.AssetKey.TypeId:x16}",
			fileId = $"0x{entry.AssetKey.FileId:x16}",
			kind = CliPatchPrimitives.DescribeKind(entry.AssetKey.TypeId),
			entryIndex = entry.EntryIndex,
			source = entry.SourceFilePath,
			tocDataSize = entry.TocDataSize,
			streamSize = entry.StreamSize,
			gpuResourceSize = entry.GpuResourceSize,
		};

	private static string FormatPatchEntries(CliPatchArchiveSummary summary)
	{
		var lines = new List<string>
		{
			$"Patch：{summary.TocPath}",
			$"条目数：{summary.EntryCount}（toc {summary.TocFileSize} B / stream {summary.StreamFileSize} B / gpu {summary.GpuResourceFileSize} B）",
		};
		foreach (var entry in summary.Entries)
		{
			lines.Add($"  {entry.Kind,-14} {entry.TypeId}  {entry.FileId}  toc={entry.TocDataSize} stream={entry.StreamSize} gpu={entry.GpuResourceSize}");
		}
		return string.Join(Environment.NewLine, lines);
	}

	private static string FormatEquipmentFacts(CliEquipmentFactResult result, string? kind)
	{
		var lines = new List<string>
		{
			$"装备权威表：{result.SourcePath}（locale={result.PreferredLocale}，kind={kind ?? "all"}）",
			$"命中 {result.KitCount} 个套装，去重后 {CliEquipmentFacts.DistinctUnitKeys(result).Count} 个 Unit AssetKey：",
		};
		foreach (var kit in result.Kits)
		{
			lines.Add($"  [{kit.Category}] {kit.DisplayName}  archive={kit.ArchiveId}  units={kit.Units.Count}");
			foreach (var unit in kit.Units)
				lines.Add($"      {unit.TypeId}  {unit.FileId}  slot={unit.Slot} pt={unit.PieceType} {unit.PartKind}/{unit.BodyVariant} weight={unit.Weight} tone={unit.Tone}");
		}
		return string.Join(Environment.NewLine, lines);
	}

	private static string FormatEquipmentFactsDetail(CliEquipmentFactResult result)
		=> CliOutput.ToJson(new { ok = true, equipment = result });

	private static string FormatUnitStructures(IReadOnlyList<CliUnitStructureSummary> units)
	{
		var lines = new List<string>();
		foreach (var unit in units)
		{
			lines.Add($"Unit {unit.UnitKey}（{unit.Kind}）version={unit.Version} nameHash={unit.NameHash}");
			lines.Add($"  骨骼组 {unit.BoneGroupCount} 个（共 {unit.TotalBones} 根）  bonesRef={unit.BonesRef}  已从 Patch 解析={unit.BonesResolvedFromPatch}");
			lines.Add($"  自定义：body={unit.Customization.BodyType} slot={unit.Customization.Slot} weight={unit.Customization.Weight} piece={unit.Customization.PieceType}");
			lines.Add($"  流 {unit.Streams.Count} 个，材质绑定 {unit.MaterialBindingCount} 条，mesh {unit.Meshes.Count} 个：");
			foreach (var stream in unit.Streams)
				lines.Add($"    流#{stream.Index}  顶点={stream.NumVertices}  stride={stream.VertexStride}  索引={stream.NumIndices}  分量=[{string.Join(", ", stream.Components)}]");
			foreach (var mesh in unit.Meshes)
				lines.Add($"    mesh#{mesh.Index}  id=0x{mesh.MeshId:x8}  lod={mesh.LodIndex}  stream={mesh.StreamIndex}  材质={mesh.NumMaterials}  截面={mesh.NumSections}  可见={mesh.IsVisual}  剔除={mesh.IsCulling}  {DescribeUnitMeshSemantic(mesh)}");
		}
		return lines.Count == 0 ? "没有匹配的 Unit。" : string.Join(Environment.NewLine, lines);
	}

	private static string DescribeUnitMeshSemantic(CliUnitMeshSummary mesh)
	{
		var parts = new List<string>();
		if (!string.IsNullOrEmpty(mesh.SemanticName)) parts.Add($"name={mesh.SemanticName}");
		if (!string.IsNullOrEmpty(mesh.Slot)) parts.Add($"slot={mesh.Slot}");
		if (!string.IsNullOrEmpty(mesh.PieceType)) parts.Add($"piece={mesh.PieceType}");
		if (!string.IsNullOrEmpty(mesh.BodyType)) parts.Add($"body={mesh.BodyType}");
		return parts.Count == 0 ? string.Empty : "语义{" + string.Join(" ", parts) + "}";
	}

	private static string FormatUnitGeometry(IReadOnlyList<CliUnitGeometrySummary> units)
	{
		var lines = new List<string>();
		foreach (var unit in units)
		{
			lines.Add($"Unit {unit.UnitKey}  几何事实：mesh {unit.MeshCount} 个，可见 {unit.VisibleMeshCount} 个；可渲染={unit.HasRenderableVisibleGeometry}  完全隐藏={unit.IsFullyHidden}");
			foreach (var mesh in unit.Meshes)
				lines.Add($"    mesh#{mesh.MeshInfoIndex}  lod={mesh.LodIndex}  顶点={mesh.VertexCount}  三角形={mesh.TriangleCount}  可见={mesh.IsVisualMesh}  剔除={mesh.IsCullingMesh}  质量={mesh.Quality}");
		}
		return lines.Count == 0 ? "没有匹配的 Unit。" : string.Join(Environment.NewLine, lines);
	}

	private static string FormatUnitBones(IReadOnlyList<CliUnitBonesSummary> units)
	{
		var lines = new List<string>();
		foreach (var unit in units)
		{
			lines.Add($"Unit {unit.UnitKey}  骨骼组 {unit.BoneGroupCount} 个（共 {unit.TotalBones} 根）  名字表 {unit.BoneNameCount} 条");
			foreach (var group in unit.Groups)
				lines.Add($"    组#{group.Index}  numBones={group.NumBones}  重映射={group.RemapCount}  realIndices=[{string.Join(", ", group.RealIndices.Take(12))}{(group.RealIndices.Count > 12 ? ", ..." : string.Empty)}]");
			if (unit.BoneNames.Count > 0)
				lines.Add($"    骨骼名：{string.Join(", ", unit.BoneNames.Take(24))}{(unit.BoneNames.Count > 24 ? ", ..." : string.Empty)}");
		}
		return lines.Count == 0 ? "没有匹配的 Unit。" : string.Join(Environment.NewLine, lines);
	}

	private static string RequirePlan(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Plan))
			throw new CliUserException("ImportPlanRequired", "请通过 --plan <计划文件.json> 提供已导出的导入计划。");
		return options.Plan;
	}

	private static string RequireBatchImportPlan(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Plan))
			throw new CliUserException("BatchImportPlanRequired", "请通过 --plan <批量导入计划.json> 提供计划文件。 ");
		return options.Plan;
	}

	private static string RequireModDeletionPlan(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Plan))
			throw new CliUserException("ModDeletionPlanRequired", "请通过 --plan <删除计划.json> 提供已导出的删除计划。 ");
		return options.Plan;
	}

	private static string RequireProfileAlignPlan(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Plan))
			throw new CliUserException("ProfileAlignPlanRequired", "请通过 --plan <Profile对齐计划.json> 提供已导出的对齐计划。 ");
		return options.Plan;
	}

	private static string RequireDeploymentPlan(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Plan))
			throw new CliUserException("DeploymentPlanRequired", "请通过 --plan <部署计划.json> 提供已导出的部署计划。");
		return options.Plan;
	}

	private static string RequireDeactivationPlan(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Plan))
			throw new CliUserException("DeactivationPlanRequired", "请通过 --plan <停用计划.json> 提供已导出的停用计划。");
		return options.Plan;
	}

	private static string RequireLibrarySyncPlan(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Plan))
			throw new CliUserException("LibrarySyncPlanRequired", "请通过 --plan <库对账计划.json> 提供计划文件。 ");
		return options.Plan;
	}



	private static string RequireModExportPlan(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Plan))
			throw new CliUserException("ModExportPlanRequired", "请通过 --plan <Mod导出计划.json> 提供计划文件。 ");
		return options.Plan;
	}

	private static string RequirePatchResourcePlan(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Plan))
			throw new CliUserException("PatchResourcePlanRequired", "请通过 --plan <Patch资源重打包计划.json> 提供计划文件。 ");
		return options.Plan;
	}

	private static string RequireHelmetMergePlan(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Plan))
			throw new CliUserException("HelmetMergePlanRequired", "请通过 --plan <头盔合并计划.json> 提供计划文件。 ");
		return options.Plan;
	}

	private static string RequireCrossArmorPlan(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Plan))
			throw new CliUserException("CrossArmorPlanRequired", "请通过 --plan <跨护甲计划.json> 提供计划文件。 ");
		return options.Plan;
	}

	private static string RequireArmorNormalizePlan(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Plan)) throw new CliUserException("ArmorNormalizePlanRequired", "请通过 --plan <护甲规整计划.json> 提供计划文件。 ");
		return options.Plan;
	}

	private static string RequireGameDataIndexPlan(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Plan))
			throw new CliUserException("GameDataIndexPlanRequired", "请通过 --plan <GameData索引计划.json> 提供计划文件。 ");
		return options.Plan;
	}

	private static string RequireAssetMetadataPlan(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Plan))
			throw new CliUserException("AssetMetadataPlanRequired", "请通过 --plan <资产元数据计划.json> 提供计划文件。 ");
		return options.Plan;
	}

	private static string RequireSameKeyPlan(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Plan))
			throw new CliUserException("SameKeyPlanRequired", "请通过 --plan <Same-key重构计划.json> 提供计划文件。 ");
		return options.Plan;
	}

	private static string RequireBatchPatchRepairPlan(CliGlobalOptions options)
	{
		if (string.IsNullOrWhiteSpace(options.Plan))
			throw new CliUserException("BatchRepairPlanRequired", "请通过 --plan <批量 Patch 修复计划.json> 提供计划文件。 ");
		return options.Plan;
	}

	private static string FormatSourceModelInspection(SourceModelInspection inspection)
	{
		var lines = new List<string>
		{
			$"源模型：{inspection.ModelPath}（MDL v{inspection.Version}，{inspection.ModelName}）",
			$"  顶点文件：{inspection.VertexPath}",
			$"  索引文件：{inspection.IndexPath}（strip group 步长 {(inspection.UsedV7IndexStride ? "v7 / 33 字节" : "v6 / 25 字节")}）",
			$"  骨骼：{inspection.BoneCount} 根（有名字 {inspection.NamedBoneCount} 根），jiggle 骨 {inspection.JiggleBoneCount} 根",
			$"  bodypart：{inspection.BodyPartCount} 个，材质：{inspection.MaterialCount} 个",
			$"  几何：LOD0 顶点 {inspection.Lod0VertexCount}，装配后顶点 {inspection.GeometryVertexCount}，三角形 {inspection.TriangleCount}",
		};

		if (inspection.JiggleParents.Count > 0)
		{
			lines.Add("  jiggle 骨的父骨分布：");
			lines.AddRange(inspection.JiggleParents.Select(parent => $"    {parent.ParentName} × {parent.Count}"));
		}

		// 逐根列出参数：这既是报告，也是"运行时该复现什么"的清单。
		// 只打印前 12 根（整份在 --json 里），避免几十根的时候刷屏。
		if (inspection.JiggleBones.Count > 0)
		{
			const int inlineLimit = 12;
			lines.Add($"  jiggle 骨参数（共 {inspection.JiggleBones.Count} 根，此处列前 {Math.Min(inlineLimit, inspection.JiggleBones.Count)} 根；完整内容见 --json）：");
			lines.AddRange(inspection.JiggleBones.Take(inlineLimit).Select(bone =>
				$"    [{bone.BoneIndex,3}] {bone.BoneName,-22} 父={bone.ParentName,-26} "
				+ $"flags=0x{bone.Flags:x2}({string.Join(",", bone.FlagNames)}) "
				+ $"len={bone.Parameters.Length:F1} mass={bone.Parameters.TipMass:F0} "
				+ $"yaw={bone.Parameters.YawStiffness:F0}/{bone.Parameters.YawDamping:F1} "
				+ $"pitch={bone.Parameters.PitchStiffness:F0}/{bone.Parameters.PitchDamping:F1} "
				+ $"ang={bone.Parameters.AngleLimit:F3} "
				+ $"pos=({bone.WorldPosition.X:F3},{bone.WorldPosition.Y:F3},{bone.WorldPosition.Z:F3})"));
			if (inspection.JiggleBones.Count > inlineLimit)
				lines.Add($"    … 另有 {inspection.JiggleBones.Count - inlineLimit} 根未在终端展开");
		}

		// 每根 jiggle 骨带多少顶点：完整版"插哪些节点、把哪些顶点改指过去"的依据。
		// Dominant 才是"这块几何归它"；Covered 只说明它参与过（可能权重极小）。
		if (inspection.JiggleWeights.Count > 0)
		{
			var weighted = inspection.JiggleWeights.Where(item => item.DominantCount > 0).ToArray();
			var empty = inspection.JiggleWeights.Count - weighted.Length;
			lines.Add($"  jiggle 骨的顶点归属（LOD0）：有主导顶点的 {weighted.Length} 根，"
				+ $"没有的 {empty} 根（后者不必插节点）");
			const int weightLimit = 15;
			lines.AddRange(weighted
				.OrderByDescending(item => item.DominantCount)
				.ThenBy(item => item.BoneName, StringComparer.Ordinal)
				.Take(weightLimit)
				.Select(item => $"    {item.BoneName,-22} 主导顶点 {item.DominantCount,6}  参与顶点 {item.VertexCount,6}"));
			if (weighted.Length > weightLimit)
				lines.Add($"    … 另有 {weighted.Length - weightLimit} 根有主导顶点的未展开（完整内容见 --json）");
		}

		if (inspection.Diagnostics.Count > 0)
		{
			lines.Add($"  诊断 {inspection.Diagnostics.Count} 条：");
			lines.AddRange(inspection.Diagnostics.Select(item => $"    [{item.Code}] {item.Message}"));
		}

		return string.Join(Environment.NewLine, lines);
	}


	/// <summary>
	/// 读一份路径清单（每行一个绝对路径；空行与 <c>#</c> 开头的行忽略）。
	/// <para>
	/// <b>为什么需要清单文件。</b>Windows 命令行上限 32767 字符。一个中文整合包里 140 个 VPK 的
	/// 绝对路径就有近 3 万字符，拼进参数会在 <c>CreateProcess</c> 那一步就失败，而报的是
	/// 「文件名或扩展名太长」（Win32 206）——那个错误码叫"文件名"，实际说的是命令行。
	/// </para>
	/// </summary>
	private static IReadOnlyList<string> ReadPathList(string? listPath, string optionName)
	{
		if (string.IsNullOrWhiteSpace(listPath)) return [];
		var full = Path.GetFullPath(listPath);
		if (!File.Exists(full))
			throw new CliUserException("PathListNotFound", $"{optionName} 指定的清单文件不存在：{full}");

		var paths = new List<string>();
		foreach (var line in File.ReadAllLines(full))
		{
			var trimmed = line.Trim().Trim('"');
			if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
			paths.Add(trimmed);
		}

		return paths;
	}

	private static bool Matches(IReadOnlyList<string> actual, params string[] expected)
		=> actual.Count == expected.Length && actual.SequenceEqual(expected, StringComparer.Ordinal);

	/// <summary>
	/// 读 <c>--treat-as-list</c>：每行「&lt;绝对路径&gt;\t model|material」。
	/// <para>
	/// <b>路径必须在本次输入集合里。</b>清单写错一个字就该报错，而不是静默退化成"自动判断"——
	/// 那正是这个开关要消灭的行为（把塞了展示模型的材质包当角色转，死在模型解析上）。
	/// </para>
	/// </summary>
	private static Dictionary<string, string> ReadTreatAsList(string? listPath, HashSet<string> knownPaths)
	{
		var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		if (string.IsNullOrWhiteSpace(listPath)) return map;
		if (!File.Exists(listPath))
			throw new CliUserException("FileNotFound", $"找不到 --treat-as-list 指向的清单：{listPath}");

		var lineNumber = 0;
		foreach (var line in File.ReadAllLines(listPath))
		{
			lineNumber++;
			if (string.IsNullOrWhiteSpace(line)) continue;
			var parts = line.Split(['\t', '|'], 2, StringSplitOptions.TrimEntries);
			if (parts.Length != 2)
				throw new CliUserException("InvalidOption",
					$"--treat-as-list 第 {lineNumber} 行不是「<路径>\t model|material」：{line}");

			var kind = parts[1].ToLowerInvariant();
			if (kind is not ("model" or "material"))
				throw new CliUserException("InvalidOption",
					$"--treat-as-list 第 {lineNumber} 行只接受 model / material，实际是 '{parts[1]}'。");

			var full = Path.GetFullPath(parts[0]);
			if (!knownPaths.Contains(full))
				throw new CliUserException("InvalidOption",
					$"--treat-as-list 里的这个 VPK 不在本次输入里：{parts[0]}");

			map[full] = kind;
		}

		return map;
	}
	private static void Emit(CliGlobalOptions options, object json, Func<string> human)
	{
		if (options.Json) CliOutput.WriteJson(json);
		else Console.WriteLine(human());
	}

	private static void WriteError(bool json, string code, string message)
	{
		if (json) CliOutput.WriteJson(new { ok = false, error = new { code, message } });
		else Console.Error.WriteLine($"错误 [{code}]：{message}");
	}

	private static string GetVersion()
		=> Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
			?? Assembly.GetExecutingAssembly().GetName().Version?.ToString()
			?? "dev";

	private static string FormatGameLocate(CliWorkspace workspace, GameDataLocation? location)
	{
		var lines = new List<string>();
		if (location is null)
		{
			lines.Add("自动查找：未在本机的 Steam 库中找到《绝地潜兵 2》。");
		}
		else
		{
			lines.Add($"检测到的 GameData：{location.GameDataDirectory}");
			lines.Add($"游戏目录：{location.GameDirectory}");
			lines.Add($"命中的 Steam 库：{location.MatchedSteamLibrary}");
			lines.Add($"已检查的 Steam 库：{location.ExaminedSteamLibraries.Count} 个");
		}
		lines.Add($"管理器当前配置：{workspace.GameDataRoot ?? "（未配置）"}");
		if (location is not null && workspace.GameDataRoot is not null)
		{
			var configured = workspace.GameDataRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			lines.Add(string.Equals(configured, location.GameDataDirectory, StringComparison.OrdinalIgnoreCase)
				? "一致性：配置与检测结果一致。"
				: "一致性：配置与检测结果不一致；如需采用检测结果，请在管理器设置页点击 GameData 的“重置”。");
		}
		if (workspace.Issues.Count > 0) lines.Add($"提示：{string.Join("；", workspace.Issues)}");
		return string.Join(Environment.NewLine, lines);
	}

	private static string FormatStatus(CliWorkspace workspace)
		=> string.Join(Environment.NewLine,
		[
			$"管理器目录：{workspace.ManagerRoot ?? "（未提供）"}",
			$"Mod 库：{workspace.LibraryRoot ?? "（未配置）"}",
			$"GameData：{workspace.GameDataRoot ?? "（未配置）"}",
			workspace.Issues.Count == 0 ? "状态：命令行检查就绪。" : $"提示：{string.Join("；", workspace.Issues)}",
		]);

	private static string FormatModList(LibrarySnapshot snapshot)
	{
		var lines = snapshot.Nodes.Values
			.OrderBy(node => node.Metadata.Kind)
			.ThenBy(node => node.Metadata.Name, StringComparer.OrdinalIgnoreCase)
			.Select(node => $"[{node.Metadata.Kind}] {CliProjections.FormatId(node.Id)}  {node.Metadata.Name}  Patch 组：{node.PatchGroups.Count}");
		return $"Mod 共 {snapshot.Nodes.Count} 个：{Environment.NewLine}" + string.Join(Environment.NewLine, lines);
	}

	private static string FormatMod(ModNode node, LibrarySnapshot snapshot)
	{
		var graph = OptionRelationshipGraph.Create(snapshot);
		return string.Join(Environment.NewLine,
		[
			$"{node.Metadata.Name} [{node.Metadata.Kind}]",
			$"ID：{CliProjections.FormatId(node.Id)}",
			$"Patch 组：{node.PatchGroups.Count}",
			$"直接选项：{graph.GetDirectOptions(node.Id).Count}",
			$"父选项：{graph.GetParents(node.Id).Count}",
		]);
	}

	private static string FormatModExportPlan(CliModExportPlanDocument document, string outputPath)
	{
		var status = document.IsReady
			? $"Mod 导出计划已写出：根节点 {document.Nodes.FirstOrDefault()?.Name ?? document.Request.NodeId}；节点 {document.Nodes.Count} 个；文件 {document.Nodes.Sum(node => node.Files.Count)} 个。"
			: $"Mod 导出计划已写出，但当前不可执行：{document.Diagnostics.Count(diagnostic => diagnostic.Blocking)} 个阻断项。";
		return $"{status}{Environment.NewLine}计划：{outputPath}{Environment.NewLine}apply 会输出带 manifest.json 的压缩包，不会修改 Mod 库或部署。";
	}

	private static string FormatModExportValidation(CliModExportValidationResult validation)
	{
		if (validation.IsValid)
			return $"Mod 导出计划验证通过：节点 {validation.Current!.Document.Nodes.Count} 个；文件 {validation.Current.Document.Nodes.Sum(node => node.Files.Count)} 个。";
		var blocking = validation.Diagnostics.Where(diagnostic => diagnostic.Blocking).Take(5).ToArray();
		return blocking.Length == 0
			? "Mod 导出计划验证未通过；请查看 JSON 结果。"
			: $"Mod 导出计划验证未通过：{string.Join("；", blocking.Select(diagnostic => $"[{diagnostic.Code}] {diagnostic.Message}"))}";
	}

	private static string FormatModExportExecution(CliModExportExecutionResult execution)
	{
		if (execution.Success)
			return $"Mod 已导出：节点 {execution.ExportedNodeCount} 个；文件 {execution.ExportedFileCount} 个；压缩包：{execution.ZipPath}。"
			+ (execution.OverwroteExisting ? " 已替换同名旧压缩包。" : string.Empty);
		var blocking = execution.Diagnostics.Where(diagnostic => diagnostic.Blocking).Take(5).ToArray();
		return blocking.Length == 0
			? "Mod 导出未完成；请查看 JSON 结果或日志。"
			: $"Mod 导出未完成：{string.Join("；", blocking.Select(diagnostic => $"[{diagnostic.Code}] {diagnostic.Message}"))}";
	}

	private static string FormatModAnalysis(CliModAnalysisDocument analysis)
	{
		var entries = analysis.PatchGroups.Sum(group => group.Entries.Count);
		var references = analysis.PatchGroups.Sum(group => group.References.Count);
		var units = analysis.PatchGroups.Sum(group => group.Entries.Count(entry => entry.Unit is not null));
		var blocking = analysis.Diagnostics.Count(diagnostic => diagnostic.Blocking)
			+ analysis.PatchGroups.Sum(group => group.Diagnostics.Count(diagnostic => diagnostic.Blocking));
		return $"Patch 深度分析：{analysis.Source.Name}；Patch 组 {analysis.PatchGroups.Count}；条目 {entries}；引用 {references}；Unit {units}；阻断诊断 {blocking}。"
			+ (analysis.IsReady
				? " 未写入 Mod 库、缓存、SQLite 或 GameData。"
				: " 返回了可读的部分结果；请查看 JSON 中的 diagnostics。");
	}

	private static string FormatModExternalInspection(CliModExternalInspectionDocument inspection)
	{
		var blocking = inspection.Diagnostics.Count(diagnostic => diagnostic.Blocking);
		return $"外部组件检查：{inspection.Source.Name}；可安全部署 {inspection.Files.Count} 个；未识别候选 {inspection.UnrecognizedExternalPaths.Count} 个；同 Mod 冲突 {inspection.Conflicts.Count} 个；阻断诊断 {blocking}。"
			+ (inspection.IsReady
				? " 未写入缓存、SQLite、Mod 库或 GameData。"
				: " 已拒绝把存在冲突或无法读取的组件纳入自动部署；请查看 JSON 中的 diagnostics。");
	}

	private static object CreateModImageInspectionProjection(CliModImageInspection inspection)
		=> new
		{
			modId = CliProjections.FormatId(inspection.Node.Id),
			modName = inspection.Node.Metadata.Name,
			directory = inspection.Directory,
			resolvedImagePath = inspection.ResolvedImagePath,
			canonicalImagePaths = inspection.CanonicalImagePaths,
		};

	private static object CreateModImageMutationProjection(CliModImageMutationResult result)
		=> new
		{
			operation = result.Operation,
			modId = CliProjections.FormatId(result.Node.Id),
			modName = result.Node.Metadata.Name,
			sourcePath = result.SourcePath,
			destinationPath = result.DestinationPath,
			removedPaths = result.RemovedPaths,
			resolvedImagePath = result.ResolvedImagePath,
			deployment = "not-performed",
		};

	private static string FormatModImageInspection(CliModImageInspection inspection)
		=> string.Join(Environment.NewLine,
		[
			$"{inspection.Node.Metadata.Name} 的图像",
			$"目录：{inspection.Directory}",
			$"当前图像：{inspection.ResolvedImagePath ?? "（未找到）"}",
			$"规范 icon 文件：{(inspection.CanonicalImagePaths.Count == 0 ? "（无）" : string.Join("；", inspection.CanonicalImagePaths))}",
		]);

	private static string FormatModImageMutation(CliModImageMutationResult result)
		=> string.Join(Environment.NewLine,
		new[]
		{
			$"已{(result.Operation == "set" ? "更新" : "清除")} Mod 图像：{result.Node.Metadata.Name}",
			result.DestinationPath is null ? string.Empty : $"目标：{result.DestinationPath}",
			$"移除规范 icon 文件：{result.RemovedPaths.Count}",
			$"当前解析图像：{result.ResolvedImagePath ?? "（未找到）"}",
			"未修改 Patch、配置文件、选项状态或部署。",
		}.Where(line => !string.IsNullOrWhiteSpace(line)));

	private static string FormatOptionAllHostsInspection(ModNode option, OptionAllHostsRelationshipSnapshot scope)
	{
		var state = scope.CanMutate ? "可批量修改" : "不可批量修改";
		var enabled = scope.EligibleHosts.Count(host => host.Enabled);
		return $"选项主体范围：{option.Metadata.Name}；{state}；已验证直属主体 {scope.EligibleHosts.Count}；已启用 {enabled}；问题 {scope.Issues.Count}；孤儿状态 {scope.OrphanActivationStates.Count}。";
	}

	private static string FormatOptionAllHostsMutation(CliOptionAllHostsMutationResult result)
	{
		var hosts = result.Mutation.After.EligibleHosts.Count;
		if (!result.Mutation.Changed)
			return $"选项“{result.Option.Metadata.Name}”的 {hosts} 个已验证直属主体已处于目标状态。未自动部署。";
		return $"已为 {hosts} 个已验证直属主体{(result.RequestedEnabled ? "启用" : "禁用")}选项“{result.Option.Metadata.Name}”。未自动部署。";
	}

	private static string FormatModRelationshipMutation(ModRelationshipMutationResult result, bool adding)
	{
		if (!result.Changed)
			return "Mod 父子关系未发生变化。未自动部署。";
		var relationCount = adding ? result.AddedRelationOptionIds.Count : result.RemovedRelationOptionIds.Count;
		var profileText = adding && result.AffectedProfileIds.Count > 0
			? $"已从 {result.AffectedProfileIds.Count} 个配置文件释放这些新选项。"
			: string.Empty;
		return $"已{(adding ? "添加" : "移除")} {relationCount} 条 Option 父级关系；{profileText}未自动部署。";
	}

	private static string FormatProfileList(LibrarySnapshot snapshot)
	{
		var lines = snapshot.Profiles
			.OrderBy(profile => profile.Name, StringComparer.OrdinalIgnoreCase)
			.Select(profile => $"{(snapshot.ActiveProfileId == profile.Id ? "* " : string.Empty)}{CliProjections.FormatId(profile.Id)}  {profile.Name}  逻辑条目：{profile.Entries.Count}");
		return $"配置文件共 {snapshot.Profiles.Count} 个：{Environment.NewLine}" + string.Join(Environment.NewLine, lines);
	}

	private static string FormatProfile(Profile profile, CliLibraryState state)
	{
		var effective = ProfileEffectiveProfileResolver.Resolve(profile, state.Snapshot, state.OptionActivations);
		return string.Join(Environment.NewLine,
		[
			$"{profile.Name}",
			$"ID：{CliProjections.FormatId(profile.Id)}",
			$"逻辑条目：{profile.Entries.Count}",
			$"实际部署展开条目：{effective.Entries.Count}",
		]);
	}

	private static string FormatProfileAlignSpecification(CliProfileAlignSpecDocument specification, string outputPath)
		=> $"已导出 Profile 对齐规格：{outputPath}{Environment.NewLine}Profile：{specification.ExpectedProfileName}；当前逻辑条目：{specification.EntryNodeIds.Count}；活动状态策略：{specification.ActiveMode}。";

	private static string FormatProfileAlignInspection(CliProfileAlignPlanDocument document)
	{
		var status = document.IsReady ? "可生成计划" : "存在阻断项";
		return $"Profile 对齐检查：{status}；当前条目 {document.Changes.CurrentEntryCount} → 目标条目 {document.Changes.TargetEntryCount}；成员变化={(document.Changes.EntriesChanged ? "是" : "否")}；活动配置变化={(document.Changes.ActiveProfileChanged ? "是" : "否")}；阻断诊断 {document.Diagnostics.Count(diagnostic => diagnostic.Blocking)}。";
	}

	private static string FormatProfileAlignPlan(CliProfileAlignPlanDocument document, string outputPath)
		=> $"已导出 Profile 对齐计划：{outputPath}{Environment.NewLine}" + FormatProfileAlignInspection(document) + Environment.NewLine + "validate 通过后，apply --confirm 才会仅写入 profiles.json。";

	private static string FormatProfileAlignValidation(CliProfileAlignValidationResult validation)
	{
		var status = validation.Status switch
		{
			CliProfileAlignValidationStatus.Ready => "Profile 对齐计划验证通过。",
			CliProfileAlignValidationStatus.AlreadyAligned => "Profile 已达到计划目标；无需写入。",
			_ => "Profile 对齐计划验证未通过。",
		};
		var issues = validation.Diagnostics.Count == 0
			? "无诊断。"
			: string.Join(Environment.NewLine, validation.Diagnostics.Select(diagnostic => $"- [{diagnostic.Code}] {diagnostic.Message}"));
		return $"{status}{Environment.NewLine}{issues}";
	}

	private static string FormatProfileAlignExecution(CliProfileAlignExecutionResult execution)
	{
		if (execution.Success && execution.Status == "already-aligned")
			return "Profile 已达到计划目标；未改写 profiles.json，也未部署。";
		if (execution.Success)
			return $"Profile 对齐完成：{execution.Profile?.Name ?? execution.Profile?.ProfileId ?? "<unknown>"}；仅更新 profiles.json；未部署。";
		var blocking = execution.Diagnostics.Where(diagnostic => diagnostic.Blocking).Take(5).ToArray();
		return blocking.Length == 0
			? "Profile 对齐未完成；请查看 JSON 结果或日志。"
			: $"Profile 对齐被拒绝：{string.Join("；", blocking.Select(diagnostic => $"[{diagnostic.Code}] {diagnostic.Message}"))}";
	}

	private static string FormatImportPlan(ImportPlan plan)
	{
		var blocking = plan.Diagnostics.Count(diagnostic => diagnostic.IsBlocking)
			+ plan.Items.Sum(item => item.Diagnostics?.Count(diagnostic => diagnostic.IsBlocking) ?? 0);
		return string.Join(Environment.NewLine,
		[
			$"导入前规划：{plan.DisplayName}",
			$"模式：{plan.Mode}",
			$"计划条目：{plan.Items.Count}",
			$"阻断诊断：{blocking}",
		]);
	}

	private static string FormatBatchImportInspection(CliBatchImportPlanDocument document)
		=> $"批量导入检查完成：来源 {document.Imports.Count} 个；总计划条目 {document.Imports.Sum(item => item.Import.Items.Count)} 个。不会写入 Mod 库。";

	private static string FormatBatchImportPlan(CliBatchImportPlanDocument document, string outputPath)
		=> $"已导出批量导入计划：{outputPath}{Environment.NewLine}来源：{document.Imports.Count} 个；总计划条目：{document.Imports.Sum(item => item.Import.Items.Count)}。"
			+ (document.AddToProfile is null ? string.Empty : $"{Environment.NewLine}全部来源导入后将一次加入配置：{document.AddToProfile.ProfileName}。")
			+ $"{Environment.NewLine}执行为串行：已完成来源不会因后续失败被伪装为回滚。";

	private static string FormatBatchImportValidation(CliBatchImportPlanValidationResult validation)
	{
		if (validation.IsValid) return $"批量导入验证通过：{validation.Sources.Count} 个来源均可执行。";
		var failures = validation.Sources
			.Where(source => !source.Validation.IsValid)
			.Select(source => $"- #{source.Index + 1} {source.Document.Source.RequestedPath}：{string.Join("；", source.Validation.Issues.Where(issue => issue.IsBlocking).Select(issue => $"[{issue.Code}] {issue.Message}"))}")
			.Take(5)
			.ToArray();
		return "批量导入验证未通过。" + (failures.Length == 0 ? string.Empty : Environment.NewLine + string.Join(Environment.NewLine, failures));
	}

	private static string FormatBatchImportExecution(CliBatchImportExecutionResult execution)
	{
		var completed = execution.Sources.Count(source => source.Status == "completed");
		if (execution.Success)
		{
			return $"批量导入完成：{completed}/{execution.Sources.Count} 个来源已导入。"
				+ (execution.ProfileAddition is null
					? ""
					: $" 已加入配置：{execution.ProfileAddition.ProfileName}，新增 {execution.ProfileAddition.AddedNodeIds.Count} 个可部署 Mod。")
				+ " 未自动部署。";
		}
		return $"批量导入未完整完成：状态={execution.Status}；已完成来源={completed}；错误={execution.ErrorCode ?? "见验证结果"}。"
			+ " 已完成来源保持已导入状态，CLI 未尝试猜测性回滚。";
	}

	private static string FormatLibrarySyncInspection(CliLibrarySynchronizationPlanDocument document)
	{
		var inspection = document.Inspection;
		return $"库对账检查：新增 {inspection.Added.Count}；更新 {inspection.Changed.Count}；缺失 {inspection.Missing.Count}；可写快照变更：{(inspection.HasSnapshotChanges ? "是" : "否")}。";
	}

	private static string FormatLibrarySyncPlan(CliLibrarySynchronizationPlanDocument document, string outputPath)
	{
		var inspection = document.Inspection;
		var blocking = inspection.Diagnostics.Count(diagnostic => diagnostic.Blocking);
		return string.Join(Environment.NewLine,
		[
			$"已导出库对账计划：{outputPath}",
			$"新增 {inspection.Added.Count}；更新 {inspection.Changed.Count}；缺失 {inspection.Missing.Count}；已冻结新增 ID：{inspection.Added.Count}",
			$"阻断诊断：{blocking}。该流程只会更新 library.json 的节点记录，不会修改物理 Mod、Profile、激活状态或部署。",
		]);
	}

	private static string FormatLibrarySyncValidation(CliLibrarySynchronizationValidationResult validation)
	{
		var status = validation.IsValid ? "库对账验证通过。" : "库对账验证未通过。";
		var issues = validation.Diagnostics.Count == 0
			? "无诊断。"
			: string.Join(Environment.NewLine, validation.Diagnostics.Select(diagnostic => $"- [{diagnostic.Code}] {diagnostic.Message}"));
		return $"{status}{Environment.NewLine}{issues}";
	}

	private static string FormatLibrarySyncExecution(CliLibrarySynchronizationExecutionResult execution)
	{
		if (execution.Success)
		{
			return execution.Changed
				? $"库对账完成：新增 {execution.AddedNodeIds.Count}；更新 {execution.ChangedNodeIds.Count}。只更新了 library.json 节点记录。"
				: "库对账完成：当前库无需更新，未写入任何文件。";
		}
		var blocking = execution.Diagnostics.Where(diagnostic => diagnostic.Blocking).Take(5).ToArray();
		return blocking.Length == 0
			? "库对账未完成；未写入任何文件，请查看 JSON 结果或日志。"
			: $"库对账被拒绝：{string.Join("；", blocking.Select(diagnostic => $"[{diagnostic.Code}] {diagnostic.Message}"))}";
	}











	private static object CreateDeploymentPlanProjection(CliDeploymentPlanDocument document)
		=> new
		{
			document.Schema,
			document.Version,
			document.CreatedUtc,
			document.PlanId,
			ready = document.IsReady,
			target = document.Target,
			profile = document.Profile,
			ownership = document.Ownership,
			inputFingerprint = document.InputFingerprint,
			patches = document.Patches,
			externalFiles = document.ExternalFiles,
			lua = document.Lua,
			diagnostics = document.Diagnostics,
		};

	private static object CreateModExportValidationProjection(CliModExportValidationResult validation)
		=> new
		{
			isValid = validation.IsValid,
			requestedInputFingerprint = validation.Document.InputFingerprint,
			recomputedInputFingerprint = validation.Current?.Document.InputFingerprint,
			requestedNodes = validation.Document.Nodes,
			recomputedNodes = validation.Current?.Document.Nodes,
			diagnostics = validation.Diagnostics,
		};

	private static object CreateDeploymentValidationProjection(CliDeploymentValidationResult validation)
		=> new
		{
			isValid = validation.IsValid,
			requestedPlanId = validation.Document.PlanId,
			recomputedPlanId = validation.Current?.Document.PlanId,
			current = validation.Current is null ? null : CreateDeploymentPlanProjection(validation.Current.Document),
			diagnostics = validation.Diagnostics,
		};

	private static object CreateDeploymentExecutionProjection(CliDeploymentExecutionResult execution)
		=> new
		{
			execution.Success,
			execution.DeploymentMethod,
			operations = execution.ApplyResult?.Operations.Select(operation => new
			{
				kind = operation.Operation.Kind.ToString().ToLowerInvariant(),
				operation.Operation.TargetPath,
				operation.Success,
				method = operation.Method?.ToString().ToLowerInvariant(),
				operation.ErrorCode,
				operation.Message,
			}).ToArray() ?? Array.Empty<object>(),
			state = execution.ApplyResult?.StateReport,
			diagnostics = execution.Diagnostics,
		};

	private static object CreateDeactivationPlanProjection(CliDeactivationPlanDocument document)
		=> new
		{
			document.Schema,
			document.Version,
			document.CreatedUtc,
			document.PlanId,
			ready = document.IsReady,
			target = document.Target,
			ownership = document.Ownership,
			patches = document.Patches,
			externalFiles = document.ExternalFiles,
			diagnostics = document.Diagnostics,
		};

	private static object CreateDeactivationValidationProjection(CliDeactivationValidationResult validation)
		=> new
		{
			isValid = validation.IsValid,
			requestedPlanId = validation.Document.PlanId,
			recomputedPlanId = validation.Current?.Document.PlanId,
			current = validation.Current is null ? null : CreateDeactivationPlanProjection(validation.Current.Document),
			diagnostics = validation.Diagnostics,
		};

	private static object CreateLibrarySyncPlanProjection(CliLibrarySynchronizationPlanDocument document)
		=> new
		{
			document.Schema,
			document.Version,
			document.CreatedUtc,
			ready = document.IsReady,
			document.InputFingerprint,
			request = document.Request,
			inspection = document.Inspection,
		};

	private static object CreateLibrarySyncValidationProjection(CliLibrarySynchronizationValidationResult validation)
		=> new
		{
			isValid = validation.IsValid,
			requestedInputFingerprint = validation.Document.InputFingerprint,
			recomputedInputFingerprint = validation.Current?.Document.InputFingerprint,
			current = validation.Current is null ? null : CreateLibrarySyncPlanProjection(validation.Current.Document),
			diagnostics = validation.Diagnostics,
		};

	private static object CreateLibrarySyncExecutionProjection(CliLibrarySynchronizationExecutionResult execution)
		=> new
		{
			execution.Success,
			execution.Changed,
			execution.AddedNodeIds,
			execution.ChangedNodeIds,
			execution.MissingNodeIds,
			diagnostics = execution.Diagnostics,
			physicalFiles = "not-modified",
			profiles = "not-modified",
			activationState = "not-modified",
			derivedData = "not-refreshed",
			deployment = "not-performed",
		};

	private static object CreatePatchResourceRepackagingPlanProjection(CliPatchResourceRepackagingPlanDocument document)
		=> new
		{
			document.Schema,
			document.Version,
			document.CreatedUtc,
			ready = document.IsReady,
			document.InputFingerprint,
			document.LibraryRoot,
			sourceNodeIds = document.SourceNodeIds,
			patchGroups = document.PatchGroups,
			candidates = document.Candidates,
			selections = document.Selections,
			diagnostics = document.Diagnostics,
		};

	private static object CreatePatchResourceRepackagingValidationProjection(CliPatchResourceRepackagingValidationResult validation)
		=> new
		{
			isValid = validation.IsValid,
			requestedInputFingerprint = validation.Document.InputFingerprint,
			recomputedInputFingerprint = validation.Current?.Document.InputFingerprint,
			resolvedSelectionCount = validation.ResolvedSelections.Count,
			current = validation.Current is null ? null : CreatePatchResourceRepackagingPlanProjection(validation.Current.Document),
			diagnostics = validation.Diagnostics,
		};

	private static object CreatePatchResourceRepackagingExecutionProjection(CliPatchResourceRepackagingExecutionResult execution)
		=> new
		{
			execution.Success,
			execution.OutputDirectory,
			execution.PatchTocPath,
			execution.SelectedAssetCount,
			diagnostics = execution.Diagnostics,
			libraryMutation = "not-performed",
			deployment = "not-performed",
		};

	private static object CreateHelmetMergePlanProjection(CliHelmetToArmorMergePlanDocument document)
		=> new
		{
			document.Schema,
			document.Version,
			document.CreatedUtc,
			ready = document.IsReady,
			document.InputFingerprint,
			request = document.Request,
			sources = document.Sources,
			candidates = document.Candidates,
			selections = document.Selections,
			diagnostics = document.Diagnostics,
		};

	private static object CreateHelmetMergeValidationProjection(CliHelmetToArmorMergeValidationResult validation)
		=> new
		{
			isValid = validation.IsValid,
			requestedInputFingerprint = validation.Document.InputFingerprint,
			recomputedInputFingerprint = validation.Current?.Document.InputFingerprint,
			resolvedSourceCount = validation.ResolvedSelections.Count,
			resolvedCandidateCount = validation.ResolvedSelections.Sum(pair => pair.Value.Count),
			current = validation.Current is null ? null : CreateHelmetMergePlanProjection(validation.Current.Document),
			diagnostics = validation.Diagnostics,
		};

	private static object CreateHelmetMergeExecutionProjection(CliHelmetToArmorMergeExecutionResult execution)
		=> new
		{
			execution.Success,
			execution.OutputDirectory,
			sources = execution.Sources,
			diagnostics = execution.Diagnostics,
			libraryMutation = "not-performed",
			deployment = "not-performed",
		};

	private static object CreateCrossArmorPlanProjection(CliCrossArmorTransferPlanDocument document)
		=> new
		{
			document.Schema,
			document.Version,
			document.CreatedUtc,
			ready = document.IsReady,
			document.InputFingerprint,
			request = document.Request,
			source = document.Source,
			targetCandidates = document.TargetCandidates,
			plan = document.Plan,
			diagnostics = document.Diagnostics,
	};

	private static object CreateArmorNormalizationPlanProjection(CliArmorNormalizationPlanDocument document)
		=> new { document.Schema, document.Version, document.CreatedUtc, ready = document.IsReady, document.InputFingerprint, document.SourceNodeId, document.SourceModName, document.SourcePatchPaths, armors = document.Armors, diagnostics = document.Diagnostics };

	private static object CreateArmorNormalizationValidationProjection(CliArmorNormalizationValidationResult validation)
		=> new { isValid = validation.IsValid, requestedInputFingerprint = validation.Document.InputFingerprint, recomputedInputFingerprint = validation.Current?.InputFingerprint, current = validation.Current is null ? null : CreateArmorNormalizationPlanProjection(validation.Current), diagnostics = validation.Diagnostics };

	private static object CreateCrossArmorValidationProjection(CliCrossArmorTransferValidationResult validation)
		=> new
		{
			isValid = validation.IsValid,
			requestedInputFingerprint = validation.Document.InputFingerprint,
			recomputedInputFingerprint = validation.Current?.Document.InputFingerprint,
			current = validation.Current is null ? null : CreateCrossArmorPlanProjection(validation.Current.Document),
			diagnostics = validation.Diagnostics,
		};

	private static object CreateCrossArmorExecutionProjection(CliCrossArmorTransferExecutionResult execution)
		=> new
		{
			execution.Success,
			execution.OutputDirectory,
			execution.ReportPath,
			execution.OutputUnitCount,
			execution.ReplacementMeshCount,
			execution.MinifiedMeshCount,
			diagnostics = execution.Diagnostics,
			libraryMutation = "not-performed",
			deployment = "not-performed",
		};




	private static object CreateGameDataIndexProjection(CliGameDataIndexInspection inspection)
		=> new
		{
			target = new
			{
				directory = inspection.GameDataDirectory,
				readability = inspection.TargetIsValid ? "readable" : "invalid",
				installationSignature = "unverified",
			},
			index = new
			{
				state = inspection.IndexState,
				mappingTrusted = inspection.IsCurrent,
				stored = CreateGameDataIndexFingerprintNullableProjection(inspection.StoredFingerprint),
				observedSourceFingerprint = inspection.CurrentSourceFingerprint,
				archiveHashesAvailable = inspection.ArchiveHashesAvailable,
			},
			diagnostics = CreateGameDataDiagnosticsProjection(inspection.Diagnostics),
		};

	private static object CreateGameDataIndexPlanProjection(CliGameDataIndexPlanDocument document)
		=> new
		{
			document.Schema,
			document.Version,
			document.CreatedUtc,
			ready = document.IsReady,
			document.InputFingerprint,
			request = document.Request,
			inputs = document.Inputs,
			diagnostics = CreateGameDataDiagnosticsProjection(document.Diagnostics),
		};

	private static object CreateGameDataIndexValidationProjection(CliGameDataIndexPlanValidationResult validation)
		=> new
		{
			isValid = validation.IsValid,
			requestedInputFingerprint = validation.Document.InputFingerprint,
			recomputedInputFingerprint = validation.Current?.Document.InputFingerprint,
			current = validation.Current is null ? null : CreateGameDataIndexPlanProjection(validation.Current.Document),
			diagnostics = CreateGameDataDiagnosticsProjection(validation.Diagnostics),
		};

	private static object CreateGameDataIndexExecutionProjection(CliGameDataIndexExecutionResult execution)
		=> new
		{
			execution.Success,
			execution.Operation,
			execution.BaseIndexCurrent,
			execution.AdvancedEquipmentFactsCurrent,
			diagnostics = CreateGameDataDiagnosticsProjection(execution.Diagnostics),
			gameDataMutation = "not-performed",
			libraryMutation = "not-performed",
		};

	private static object CreateAssetMetadataInspectionProjection(CliAssetMetadataInspection inspection)
		=> new
		{
			managerRoot = inspection.ManagerRoot,
			settingsPath = inspection.SettingsPath,
			effectiveRepository = inspection.EffectiveRepository,
			lastCheckUtc = inspection.LastCheckUtc,
			ready = inspection.IsReady,
			local = CreateAssetMetadataSnapshotProjection(inspection.Local),
			diagnostics = CreateAssetMetadataDiagnosticsProjection(inspection.Diagnostics),
		};

	private static object CreateAssetMetadataPlanProjection(CliAssetMetadataPlanDocument document)
		=> new
		{
			document.Schema,
			document.Version,
			document.CreatedUtc,
			ready = document.IsReady,
			document.InputFingerprint,
			request = new
			{
				document.Request.RepositoryInput,
				document.Request.RepositoryFromSettings,
				document.Request.StagingRootDirectory,
			},
			inputs = new
			{
				document.Inputs.ManagerRoot,
				document.Inputs.SettingsPath,
				current = CreateAssetMetadataSnapshotProjection(document.Inputs.Current),
			},
			staging = new
			{
				document.Staging.RepositoryRawBaseUrl,
				snapshot = CreateAssetMetadataSnapshotProjection(document.Staging.Snapshot),
			},
			diagnostics = CreateAssetMetadataDiagnosticsProjection(document.Diagnostics),
		};

	private static object CreateAssetMetadataValidationProjection(CliAssetMetadataPlanValidationResult validation)
		=> new
		{
			isValid = validation.IsValid,
			requestedInputFingerprint = validation.Document.InputFingerprint,
			current = validation.Current is null ? null : CreateAssetMetadataInspectionProjection(validation.Current),
			diagnostics = CreateAssetMetadataDiagnosticsProjection(validation.Diagnostics),
		};

	private static object CreateAssetMetadataExecutionProjection(CliAssetMetadataExecutionResult execution)
		=> new
		{
			execution.Success,
			execution.SettingsUpdated,
			execution.RollbackAttempted,
			execution.RollbackSucceeded,
			execution.PreservedBackupDirectory,
			local = execution.Local is null ? null : CreateAssetMetadataSnapshotProjection(execution.Local),
			diagnostics = CreateAssetMetadataDiagnosticsProjection(execution.Diagnostics),
			gameDataMutation = "not-performed",
			libraryMutation = "not-performed",
		};

	private static object CreateAssetMetadataSnapshotProjection(CliAssetMetadataSnapshot snapshot)
		=> new
		{
			snapshot.ResourcesDirectory,
			snapshot.ManifestReadable,
			snapshot.ManifestMatchesFiles,
			snapshot.ManifestSource,
			snapshot.ManifestUpdatedAtUtc,
			snapshot.Fingerprint,
			completeAndVerified = snapshot.IsCompleteAndVerified,
			files = snapshot.Files.Select(file => new { file.FileName, file.Exists, file.Length, file.Sha256 }).ToArray(),
			diagnostics = CreateAssetMetadataDiagnosticsProjection(snapshot.Diagnostics),
		};

	private static object[] CreateAssetMetadataDiagnosticsProjection(IEnumerable<CliAssetMetadataDiagnostic> diagnostics)
		=> diagnostics.Select(diagnostic => (object)new
		{
			diagnostic.Code,
			diagnostic.Severity,
			diagnostic.Blocking,
			diagnostic.Message,
			diagnostic.Path,
		}).ToArray();

	private static object CreateGameDataArchiveListProjection(CliGameDataArchiveListInspection inspection, CliGlobalOptions options)
	{
		var page = CliGameDataPaging.Slice(
			inspection.Archives.OrderBy(archive => archive.PackageName, StringComparer.OrdinalIgnoreCase).ToArray(),
			"archive-list",
			GetGameDataIndexGeneration(inspection.Index),
			options.Limit,
			options.Cursor);
		return new
		{
			index = CreateGameDataIndexProjection(inspection.Index),
			totalCount = page.TotalCount,
			offset = page.Offset,
			limit = page.Limit,
			items = page.Items.Select(CreateGameDataArchiveSummaryProjection).ToArray(),
			page.NextCursor,
			diagnostics = CreateGameDataDiagnosticsProjection(inspection.Diagnostics),
		};
	}

	private static object CreateGameDataArchiveDetailsProjection(
		CliGameDataArchiveDetailsInspection inspection,
		CliGlobalOptions options,
		CliGameDataOverrideInspection? overrides)
	{
		var assets = inspection.Archive?.Assets
			.OrderBy(asset => asset.AssetKey.TypeId)
			.ThenBy(asset => asset.AssetKey.FileId)
			.ToArray()
			?? Array.Empty<GameDataArchiveAssetEntry>();
		var page = CliGameDataPaging.Slice(
			assets,
			$"archive-show:{inspection.RequestedArchiveId.Trim().ToLowerInvariant()}",
			GetGameDataIndexGeneration(inspection.Index),
			options.Limit,
			options.Cursor);
		return new
		{
			index = CreateGameDataIndexProjection(inspection.Index),
			requestedArchiveId = inspection.RequestedArchiveId,
			archive = inspection.Archive is null ? null : CreateGameDataArchiveSummaryProjection(inspection.Archive.Summary),
			totalAssetCount = assets.Length,
			offset = page.Offset,
			limit = page.Limit,
			assets = page.Items.Select(asset => CreateGameDataArchiveAssetProjection(asset, overrides)).ToArray(),
			page.NextCursor,
			effectiveOverride = overrides is null ? null : new
			{
				available = overrides.IsReadable,
				trusted = overrides.IsTrusted,
				scope = "data-patch-only",
				generation = overrides.OverrideGraph?.DeploymentGeneration,
			},
			diagnostics = CreateGameDataDiagnosticsProjection(inspection.Diagnostics.Concat(overrides?.Diagnostics ?? Array.Empty<CliGameDataDiagnostic>())),
		};
	}

	private static object CreateGameDataAssetLookupProjection(CliGameDataAssetLookupInspection inspection)
		=> new
		{
			index = CreateGameDataIndexProjection(inspection.Index),
			matchCount = inspection.Matches.Count,
			matches = inspection.Matches.Select(match => new
			{
				assetKey = CreateGameDataAssetKeyProjection(match.AssetKey),
				match.Found,
				archives = match.Archives.Select(CreateGameDataArchiveReferenceProjection).ToArray(),
			}).ToArray(),
			diagnostics = CreateGameDataDiagnosticsProjection(inspection.Diagnostics),
		};

	private static object CreateGameDataOverrideStatusProjection(CliGameDataOverrideInspection inspection)
	{
		var graph = inspection.OverrideGraph;
		return new
		{
			target = new
			{
				directory = inspection.GameDataDirectory,
				readability = inspection.TargetIsValid ? "readable" : "invalid",
				installationSignature = inspection.InstallationSignature,
			},
			trusted = inspection.IsTrusted,
			scope = "data-patch-only",
			status = graph is null ? null : new
			{
				generation = graph.DeploymentGeneration,
				graph.BuiltUtc,
				recordedProfileId = graph.RecordedProfileId is { } profileId ? CliProjections.FormatId(profileId) : null,
				graph.RecordedProfileRevision,
				patchGroupCount = graph.PatchGroups.Count,
				assetChainCount = graph.AssetChains.Count,
				competitionCount = graph.AssetChains.Count(chain => chain.IsCompetition),
				invalidPatchGroupCount = graph.PatchGroups.Count(group => !group.IsValid),
			},
			diagnostics = CreateGameDataDiagnosticsProjection(inspection.Diagnostics),
		};
	}

	private static object CreateGameDataOverrideListProjection(CliGameDataOverrideInspection inspection, CliGlobalOptions options)
	{
		var graph = inspection.OverrideGraph;
		var chains = graph?.AssetChains
			.Where(chain => !options.OnlyCompetition || chain.IsCompetition)
			.OrderBy(chain => chain.AssetKey.TypeId)
			.ThenBy(chain => chain.AssetKey.FileId)
			.ToArray()
			?? Array.Empty<DeployedAssetOverrideChain>();
		var page = CliGameDataPaging.Slice(
			chains,
			options.OnlyCompetition ? "override-list:competition" : "override-list:all",
			graph?.DeploymentGeneration ?? "unavailable",
			options.Limit,
			options.Cursor);
		return new
		{
			status = CreateGameDataOverrideStatusProjection(inspection),
			totalCount = page.TotalCount,
			offset = page.Offset,
			limit = page.Limit,
			onlyCompetition = options.OnlyCompetition,
			items = page.Items.Select(CreateGameDataOverrideChainSummaryProjection).ToArray(),
			page.NextCursor,
		};
	}

	private static object CreateGameDataOverrideShowProjection(CliGameDataOverrideInspection inspection, AssetKey key)
	{
		var chain = inspection.OverrideGraph?.AssetChains.FirstOrDefault(candidate => candidate.AssetKey == key);
		return new
		{
			status = CreateGameDataOverrideStatusProjection(inspection),
			assetKey = CreateGameDataAssetKeyProjection(key),
			found = chain is not null,
			isCompetition = chain?.IsCompetition ?? false,
			entries = chain?.Entries.Select(entry => CreateGameDataOverrideEntryProjection(entry, inspection.OverrideGraph!)).ToArray() ?? Array.Empty<object>(),
		};
	}

	private static object CreateGameDataBrowserProjection(CliGameDataBrowserInspection inspection, CliGlobalOptions options)
	{
		var browser = inspection.Browser;
		var items = browser?.Archives
			.OrderBy(item => item.Archive.PackageName, StringComparer.OrdinalIgnoreCase)
			.ToArray()
			?? Array.Empty<GameDataArchiveBrowserItem>();
		var page = CliGameDataPaging.Slice(
			items,
			"browser-archives",
			browser?.Fingerprint.SourceFingerprint ?? GetGameDataIndexGeneration(inspection.Index),
			options.Limit,
			options.Cursor);
		return new
		{
			index = CreateGameDataIndexProjection(inspection.Index),
			browser = browser is null ? null : new
			{
				fingerprint = CreateGameDataIndexFingerprintProjection(browser.Fingerprint),
				activeProfileId = browser.ActiveProfileId is { } activeProfileId ? CliProjections.FormatId(activeProfileId) : null,
				totalArchiveCount = page.TotalCount,
				offset = page.Offset,
				limit = page.Limit,
				archives = page.Items.Select(item => CreateGameDataBrowserArchiveProjection(item, browser.ModNames)).ToArray(),
				page.NextCursor,
				issues = CreateCoreDiagnosticsProjection(browser.Issues),
			},
			diagnostics = CreateGameDataDiagnosticsProjection(inspection.Diagnostics),
		};
	}

	private static object CreateGameDataArchiveSummaryProjection(GameDataArchiveSummary archive)
		=> new
		{
			archive.PackageName,
			archive.DisplayName,
			archive.Category,
			assetKeyCount = archive.EntryCount,
			indexStatus = archive.Status,
		};

	private static object CreateGameDataArchiveAssetProjection(GameDataArchiveAssetEntry asset, CliGameDataOverrideInspection? overrides)
	{
		var chain = overrides?.OverrideGraph?.AssetChains.FirstOrDefault(candidate => candidate.AssetKey == asset.AssetKey);
		return new
		{
			assetKey = CreateGameDataAssetKeyProjection(asset.AssetKey),
			asset.TypeName,
			asset.FriendlyName,
			asset.PartSummary,
			sharedArchives = asset.SharedPackages.Zip(asset.SharedDisplayNames, (packageName, displayName) => new { packageName, displayName }).ToArray(),
			effectiveOverride = chain is null ? null : new
			{
				trusted = overrides!.IsTrusted,
				winner = CreateGameDataOverrideWinnerProjection(chain.Winner),
				chain.IsCompetition,
			},
		};
	}

	private static object CreateGameDataArchiveReferenceProjection(ArchiveMetadata archive)
		=> new { archiveId = archive.ArchiveId, archive.DisplayName, archive.Category };

	private static object CreateGameDataAssetKeyProjection(AssetKey key)
		=> new { typeId = $"0x{key.TypeId:x16}", fileId = $"0x{key.FileId:x16}" };

	private static object CreateGameDataExtractListProjection(CliGameDataExtractListInspection inspection, CliGlobalOptions options)
	{
		// 直读枚举没有索引代，用目标目录本身作为分页代；目录不变即视为同一代。
		// Direct enumeration has no index generation, so the target directory itself is the generation.
		var page = CliGameDataPaging.Slice(
			inspection.Assets,
			"extract-list",
			$"extract:{inspection.GameDataDirectory}",
			options.Limit,
			options.Cursor);
		return new
		{
			target = new { directory = inspection.GameDataDirectory, readability = inspection.TargetIsValid ? "readable" : "invalid" },
			totalCount = page.TotalCount,
			offset = page.Offset,
			limit = page.Limit,
			items = page.Items.Select(CreateGameDataExtractAssetEntryProjection).ToArray(),
			page.NextCursor,
			diagnostics = CreateGameDataDiagnosticsProjection(inspection.Diagnostics),
		};
	}

	private static object CreateGameDataExtractAssetProjection(CliGameDataExtractAssetInspection inspection)
		=> new
		{
			target = new { directory = inspection.GameDataDirectory, readability = inspection.TargetIsValid ? "readable" : "invalid" },
			asset = inspection.Asset is null ? null : CreateGameDataExtractAssetEntryProjection(inspection.Asset),
			files = inspection.Files.Select(file => new { file.Part, file.Path, file.Size }).ToArray(),
			diagnostics = CreateGameDataDiagnosticsProjection(inspection.Diagnostics),
		};

	private static object CreateGameDataExtractArchiveProjection(CliGameDataExtractArchiveInspection inspection)
		=> new
		{
			target = new { directory = inspection.GameDataDirectory, readability = inspection.TargetIsValid ? "readable" : "invalid" },
			archiveId = inspection.RequestedArchiveId,
			assetCount = inspection.AssetCount,
			fileCount = inspection.FileCount,
			totalBytes = inspection.TotalBytes,
			outputDirectory = inspection.OutputDirectory,
			manifestPath = inspection.ManifestPath,
			diagnostics = CreateGameDataDiagnosticsProjection(inspection.Diagnostics),
		};

	private static object CreateGameDataExtractAssetEntryProjection(CliGameDataAssetEntry entry)
		=> new
		{
			entry.ArchiveId,
			entry.TypeId,
			entry.TypeName,
			entry.FileId,
			entry.TotalSize,
			entry.TocDataSize,
			entry.StreamSize,
			entry.GpuResourceSize,
		};

	private static object? CreateGameDataIndexFingerprintNullableProjection(GameDataIndexFingerprint? fingerprint)
		=> fingerprint is null ? null : CreateGameDataIndexFingerprintProjection(fingerprint);

	private static object CreateGameDataIndexFingerprintProjection(GameDataIndexFingerprint fingerprint)
		=> new
		{
			fingerprint.GameDataDirectory,
			fingerprint.BuiltUtc,
			fingerprint.ArchivesTotal,
			fingerprint.ArchivesIndexed,
			fingerprint.AssetKeysTotal,
			fingerprint.SourceFingerprint,
		};

	private static object CreateGameDataOverrideChainSummaryProjection(DeployedAssetOverrideChain chain)
		=> new
		{
			assetKey = CreateGameDataAssetKeyProjection(chain.AssetKey),
			entryCount = chain.Entries.Count,
			chain.IsCompetition,
			winner = CreateGameDataOverrideWinnerProjection(chain.Winner),
		};

	private static object CreateGameDataOverrideWinnerProjection(DeployedAssetOverrideEntry entry)
		=> new
		{
			entry.ArchiveHex16,
			entry.TargetPatchIndex,
			source = entry.SourcePatchGroupId is { } source ? new
			{
				nodeId = CliProjections.FormatId(source.NodeId),
				source.SourceArchiveHex,
				source.SourcePatchIndex,
			} : null,
			nodeId = entry.NodeId is { } nodeId ? CliProjections.FormatId(nodeId) : null,
		};

	private static object CreateGameDataOverrideEntryProjection(DeployedAssetOverrideEntry entry, DeployedOverrideGraph graph)
	{
		var group = graph.PatchGroups.FirstOrDefault(candidate => string.Equals(candidate.ArchiveHex16, entry.ArchiveHex16, StringComparison.OrdinalIgnoreCase) && candidate.TargetPatchIndex == entry.TargetPatchIndex);
		return new
		{
			entry.ArchiveHex16,
			entry.TargetPatchIndex,
			entry.IsWinner,
			source = entry.SourcePatchGroupId is { } source ? new
			{
				nodeId = CliProjections.FormatId(source.NodeId),
				source.SourceArchiveHex,
				source.SourcePatchIndex,
			} : null,
			nodeId = entry.NodeId is { } nodeId ? CliProjections.FormatId(nodeId) : null,
			sourceGroupValid = group?.IsValid ?? false,
			files = group?.Files.Select(file => new
			{
				fileName = Path.GetFileName(file.TargetPath),
				sidecarKind = file.SidecarKind.ToString().ToLowerInvariant(),
				file.Length,
			}).ToArray() ?? Array.Empty<object>(),
		};
	}

	private static object CreateGameDataBrowserArchiveProjection(GameDataArchiveBrowserItem item, IReadOnlyDictionary<ModNodeId, string> modNames)
		=> new
		{
			archive = CreateGameDataArchiveSummaryProjection(item.Archive),
			overlay = new
			{
				libraryMods = item.Overlay.LibraryModIds.Select(id => CreateGameDataModReferenceProjection(id, modNames)).ToArray(),
				activeMods = item.Overlay.ActiveModIds.Select(id => CreateGameDataModReferenceProjection(id, modNames)).ToArray(),
				effectiveMods = item.Overlay.EffectiveModIds.Select(id => CreateGameDataModReferenceProjection(id, modNames)).ToArray(),
				item.Overlay.EffectiveTargetPatchIndexes,
				effectiveAssets = item.Overlay.EffectiveAssets.Select(asset => new
				{
					assetKey = CreateGameDataAssetKeyProjection(asset.AssetKey),
					winner = asset.WinnerNodeId is { } nodeId ? CreateGameDataModReferenceProjection(nodeId, modNames) : null,
					asset.TargetPatchIndex,
					asset.HasCompetition,
				}).ToArray(),
				item.Overlay.HasCompetition,
				issues = CreateCoreDiagnosticsProjection(item.Overlay.Issues),
			},
		};

	private static object CreateGameDataModReferenceProjection(ModNodeId id, IReadOnlyDictionary<ModNodeId, string> modNames)
		=> new { nodeId = CliProjections.FormatId(id), name = modNames.GetValueOrDefault(id) ?? "未知 Mod" };

	private static object[] CreateGameDataDiagnosticsProjection(IEnumerable<CliGameDataDiagnostic> diagnostics)
		=> diagnostics.Select(diagnostic => (object)new
		{
			diagnostic.Code,
			diagnostic.Severity,
			diagnostic.Blocking,
			diagnostic.Message,
		}).ToArray();

	private static object[] CreateCoreDiagnosticsProjection(IEnumerable<CoreIssue> diagnostics)
		=> diagnostics.Select(issue => (object)new
		{
			issue.Code,
			severity = issue.Severity == CoreIssueSeverity.Error ? "error" : "warning",
			blocking = issue.Severity == CoreIssueSeverity.Error,
			issue.Message,
		}).ToArray();

	private static string GetGameDataIndexGeneration(CliGameDataIndexInspection inspection)
		=> inspection.CurrentSourceFingerprint
			?? inspection.StoredFingerprint?.SourceFingerprint
			?? $"{inspection.IndexState}:{inspection.GameDataDirectory}";

	private static object CreateBatchPatchRepairPlanProjection(CliBatchPatchRepairPlanDocument document)
		=> new
		{
			document.Schema,
			document.Version,
			document.CreatedUtc,
			ready = document.IsReady,
			document.InputFingerprint,
			document.ManagerRoot,
			document.LibraryRoot,
			gameData = document.GameData,
			selectedModCount = document.SelectedNodeIds.Count,
			outdatedModCount = document.Mods.Count(mod => mod.IsOutdated),
			eligibleModCount = document.Mods.Count(mod => mod.CanAttemptGenerate),
			mods = document.Mods,
			diagnostics = document.Diagnostics,
		};

	private static object CreateBatchPatchRepairValidationProjection(CliBatchPatchRepairValidationResult validation)
		=> new
		{
			isValid = validation.IsValid,
			requestedInputFingerprint = validation.Document.InputFingerprint,
			recomputedInputFingerprint = validation.Current?.Document.InputFingerprint,
			current = validation.Current is null ? null : CreateBatchPatchRepairPlanProjection(validation.Current.Document),
			diagnostics = validation.Diagnostics,
		};

	private static object CreateBatchPatchRepairExecutionProjection(CliBatchPatchRepairExecutionResult execution)
		=> new
		{
			execution.Success,
			execution.LibrarySnapshotUpdated,
			execution.SelectedModCount,
			execution.RepairedModCount,
			execution.SkippedModCount,
			execution.FailedModCount,
			execution.CanceledModCount,
			execution.NotStartedModCount,
			execution.BackupDirectory,
			execution.ManifestPath,
			mods = execution.Mods,
			overwrites = execution.Overwrites,
			diagnostics = execution.Diagnostics,
		};

	private static object CreateSameKeyInspectionProjection(CliSameKeyReconstructionInspection inspection)
		=> new
		{
			inspection.SourceNodeId,
			inspection.SourceModName,
			availableSourcePatchFileNames = inspection.AvailableSourcePatchFileNames,
			inspection.SelectedSourcePatchFileName,
			sourcePatch = inspection.SourcePatch,
			gameData = inspection.GameData,
			summary = inspection.Summary,
			units = inspection.Units,
			diagnostics = inspection.Diagnostics,
		};

	private static object CreateSameKeyPlanProjection(CliSameKeyReconstructionPlanDocument document)
		=> new
		{
			document.Schema,
			document.Version,
			document.CreatedUtc,
			ready = document.IsReady,
			document.InputFingerprint,
			request = document.Request,
			inspection = CreateSameKeyInspectionProjection(document.Inspection),
		};

	private static object CreateSameKeyValidationProjection(CliSameKeyReconstructionValidationResult validation)
		=> new
		{
			isValid = validation.IsValid,
			requestedInputFingerprint = validation.Document.InputFingerprint,
			recomputedInputFingerprint = validation.Current?.Document.InputFingerprint,
			current = validation.Current is null ? null : CreateSameKeyPlanProjection(validation.Current.Document),
			diagnostics = validation.Diagnostics,
		};

	private static object CreateSameKeyExecutionProjection(CliSameKeyReconstructionExecutionResult execution)
		=> new
		{
			execution.Success,
			execution.OutputDirectory,
			execution.ReportJsonPath,
			execution.ReportMarkdownPath,
			execution.OutputUnitCount,
			execution.ReplacementUnitCount,
			execution.MinifyOnlyUnitCount,
			execution.ReplacementMeshCount,
			execution.MinifiedMeshCount,
			diagnostics = execution.Diagnostics,
			libraryMutation = "not-performed",
			deployment = "not-performed",
		};

	private static object CreateImportValidationProjection(CliImportValidationResult validation)
		=> new
		{
			isValid = validation.IsValid,
			target = new
			{
				managerRoot = validation.Target.ManagerRoot,
				settingsPath = validation.Target.SettingsPath,
				libraryRoot = validation.Target.LibraryRoot,
				libraryExists = validation.Target.LibraryExists,
				librarySnapshotExists = validation.Target.LibrarySnapshotExists,
				runningManagerProcessIds = validation.Target.RunningManagerProcessIds,
			},
			addToProfile = validation.Document.AddToProfile,
			resolvedProfile = validation.ResolvedProfile,
			currentImport = validation.CurrentInspection is null ? null : CliProjections.CreateImportPlanProjection(validation.CurrentInspection.Import),
			issues = validation.Issues.Select(issue => new { code = issue.Code, message = issue.Message, isBlocking = issue.IsBlocking }).ToArray(),
		};

	private static object CreateBatchImportPlanProjection(CliBatchImportPlanDocument document)
		=> new
		{
			document.Schema,
			document.Version,
			document.CreatedUtc,
			document.PlanFingerprint,
			sourceCount = document.Imports.Count,
			addToProfile = document.AddToProfile,
			sequential = true,
			rollback = "completed-sources-are-preserved",
			imports = document.Imports.Select((import, index) => new
			{
				index,
				source = import.Source,
				sourceFingerprint = import.SourceFingerprint,
				importFingerprint = import.ImportFingerprint,
				import = CliProjections.CreateImportPlanProjection(import.Import),
			}).ToArray(),
		};

	private static object CreateBatchImportValidationProjection(CliBatchImportPlanValidationResult validation)
		=> new
		{
			isValid = validation.IsValid,
			sourceCount = validation.Sources.Count,
			sources = validation.Sources.Select(source => new
			{
				source.Index,
				sourcePath = source.Document.Source.RequestedPath,
				sourceKind = source.Document.Source.Kind,
				isValid = source.Validation.IsValid,
				validation = CreateImportValidationProjection(source.Validation),
			}).ToArray(),
		};

	private static object CreateImportExecutionProjection(
		ModImportExecutionResult result,
		string libraryRoot,
		CliImportProfileAddition? profileAddition)
		=> new
		{
			libraryRoot,
			sourceDisplayName = result.SourceDisplayName,
			importedNodeIds = result.ImportedNodeIds.Select(CliProjections.FormatId).ToArray(),
			addedNodeIds = result.AddedNodeIds.Select(CliProjections.FormatId).ToArray(),
			changedNodeIds = result.ChangedNodeIds.Select(CliProjections.FormatId).ToArray(),
			affectedNodeIds = result.AffectedNodeIds.Select(CliProjections.FormatId).ToArray(),
			initializedOptionActivationCount = result.InitializedOptionActivationCount,
			hasOptionPathConflicts = result.HasOptionPathConflicts,
			cacheInvalidation = result.CacheInvalidationStatus.ToString().ToLowerInvariant(),
			cacheInvalidationFailedNodeIds = result.CacheInvalidationFailedNodeIds.Select(CliProjections.FormatId).ToArray(),
			profileAddition,
			derivedInformation = "not-started",
			deployment = "not-performed",
		};

	private static object CreateBatchImportExecutionProjection(CliBatchImportExecutionResult execution)
	{
		var libraryRoot = execution.Validation.Target?.LibraryRoot;
		return new
		{
			execution.Status,
			execution.Success,
			sequential = true,
			rollback = "completed-sources-are-preserved",
			profileAddition = execution.ProfileAddition,
			execution.ErrorCode,
			execution.ErrorMessage,
			sources = execution.Sources.Select(source => new
			{
				source.Index,
				source.SourcePath,
				source.Status,
				result = source.Result is null || string.IsNullOrWhiteSpace(libraryRoot)
					? null
					: CreateImportExecutionProjection(source.Result, libraryRoot, null),
				source.ErrorCode,
				source.ErrorMessage,
			}).ToArray(),
			validation = CreateBatchImportValidationProjection(execution.Validation),
		};
	}

	private static object CreateNodeMetadataMutationProjection(CliNodeMetadataMutationResult result)
		=> new
		{
			changed = result.Changed,
			modId = CliProjections.FormatId(result.After.Id),
			before = new
			{
				name = result.Before.Metadata.Name,
				notes = result.Before.Metadata.Notes,
				modifiedUtc = result.Before.Metadata.ModifiedUtc,
			},
			after = new
			{
				name = result.After.Metadata.Name,
				notes = result.After.Metadata.Notes,
				modifiedUtc = result.After.Metadata.ModifiedUtc,
			},
			deployment = "not-performed",
		};

	private static object CreateOptionRelationshipMutationProjection(CliOptionRelationshipMutationResult result)
		=> new
		{
			changed = result.Mutation.Changed,
			hostModId = CliProjections.FormatId(result.Mutation.Host.HostId),
			initializedOptionActivationCount = result.InitializedStateCount,
			directOptions = result.Mutation.Host.DirectOptions.Select(state => new
			{
				optionId = CliProjections.FormatId(state.OptionId),
				enabled = state.Enabled,
				hasExplicitActivationState = state.HasExplicitActivationState,
				effectiveOrder = state.EffectiveOrder,
				position = state.Position + 1,
			}).ToArray(),
			deployment = "not-performed",
		};

	private static object CreateModRelationshipMutationProjection(ModRelationshipMutationResult result)
		=> new
		{
			changed = result.Changed,
			hostModId = CliProjections.FormatId(result.HostId),
			changedModIds = result.ChangedNodeIds.Select(CliProjections.FormatId).ToArray(),
			addedOptionParentModIds = result.AddedRelationOptionIds.Select(CliProjections.FormatId).ToArray(),
			removedOptionParentModIds = result.RemovedRelationOptionIds.Select(CliProjections.FormatId).ToArray(),
			affectedProfileIds = result.AffectedProfileIds.Select(CliProjections.FormatId).ToArray(),
			deployment = "not-performed",
		};

	private static object CreateOptionAllHostsInspectionProjection(
		ModNode option,
		OptionAllHostsRelationshipSnapshot scope)
		=> new
		{
			optionId = CliProjections.FormatId(option.Id),
			optionName = option.Metadata.Name,
			canMutate = scope.CanMutate,
			summary = new
			{
				eligibleHostCount = scope.EligibleHosts.Count,
				enabledHostCount = scope.EligibleHosts.Count(host => host.Enabled),
				disabledHostCount = scope.EligibleHosts.Count(host => !host.Enabled),
				missingExplicitStateCount = scope.EligibleHosts.Count(host => !host.HasExplicitActivationState),
				issueCount = scope.Issues.Count,
				orphanActivationStateCount = scope.OrphanActivationStates.Count,
			},
			eligibleDirectHosts = scope.EligibleHosts.Select(host => new
			{
				hostId = CliProjections.FormatId(host.HostId),
				host.HostName,
				hostKind = host.HostKind.ToString().ToLowerInvariant(),
				host.Enabled,
				host.HasExplicitActivationState,
				host.EffectiveOrder,
			}).ToArray(),
			issues = scope.Issues.Select(issue => new
			{
				issue.Code,
				issue.Message,
				hostId = issue.HostId is { } hostId ? CliProjections.FormatId(hostId) : null,
				cyclePath = issue.CyclePath?.Select(CliProjections.FormatId).ToArray() ?? Array.Empty<string>(),
			}).ToArray(),
			orphanActivationStates = scope.OrphanActivationStates,
		};

	private static object CreateOptionAllHostsMutationProjection(CliOptionAllHostsMutationResult result)
		=> new
		{
			optionId = CliProjections.FormatId(result.Option.Id),
			optionName = result.Option.Metadata.Name,
			requestedEnabled = result.RequestedEnabled,
			changed = result.Mutation.Changed,
			before = CreateOptionAllHostsScopeProjection(result.Mutation.Before),
			after = CreateOptionAllHostsScopeProjection(result.Mutation.After),
			deployment = "not-performed",
		};

	private static object CreateOptionAllHostsScopeProjection(OptionAllHostsRelationshipSnapshot scope)
		=> new
		{
			canMutate = scope.CanMutate,
			eligibleDirectHosts = scope.EligibleHosts.Select(host => new
			{
				hostId = CliProjections.FormatId(host.HostId),
				host.HostName,
				hostKind = host.HostKind.ToString().ToLowerInvariant(),
				host.Enabled,
				host.HasExplicitActivationState,
				host.EffectiveOrder,
			}).ToArray(),
			issues = scope.Issues.Select(issue => new
			{
				issue.Code,
				issue.Message,
				hostId = issue.HostId is { } hostId ? CliProjections.FormatId(hostId) : null,
				cyclePath = issue.CyclePath?.Select(CliProjections.FormatId).ToArray() ?? Array.Empty<string>(),
			}).ToArray(),
			orphanActivationStates = scope.OrphanActivationStates,
		};

	private static object CreateProfileMutationProjection(CliProfileMutationExecutionResult result)
	{
		var profileId = result.Mutation.ProfileId;
		var profile = profileId is { } id
			? result.After.Profiles.FirstOrDefault(item => item.Id == id)
			: null;
		return new
		{
			operation = result.Mutation.Operation.ToString(),
			changed = result.Mutation.Changed,
			profileId = profileId is { } value ? CliProjections.FormatId(value) : null,
			profile = profile is null
				? null
				: new
				{
					id = CliProjections.FormatId(profile.Id),
					name = profile.Name,
					logicalEntryCount = profile.Entries.Count,
					revision = profile.Revision,
				},
			affectedModIds = result.Mutation.EntryIds.Select(CliProjections.FormatId).ToArray(),
			activeProfileId = result.After.ActiveProfileId is { } active ? CliProjections.FormatId(active) : null,
			deployment = "not-performed",
		};
	}

	private static object CreateDeletionPlanProjection(SafeModDeletionPlan plan)
		=> new
		{
			scope = plan.Scope.ToString(),
			isBlocked = plan.IsBlocked,
			requestedNodes = plan.RequestedNodes.Select(item => new
			{
				id = CliProjections.FormatId(item.NodeId),
				item.Exists,
				item.WillRemove,
				item.RequestCount,
			}).ToArray(),
			libraryNodeRemovals = plan.LibraryNodeRemovals.Select(item => new
			{
				id = CliProjections.FormatId(item.NodeId),
				item.Name,
				kind = item.Kind.ToString().ToLowerInvariant(),
				item.RelativePath,
				reason = item.Reason.ToString(),
			}).ToArray(),
			retainedSharedOptions = plan.PreservedSharedOptions.Select(item => new
			{
				optionId = CliProjections.FormatId(item.OptionId),
				item.Name,
				removedHostIds = item.RemovedHostIds.Select(CliProjections.FormatId).ToArray(),
				survivingHostIds = item.SurvivingHostIds.Select(CliProjections.FormatId).ToArray(),
			}).ToArray(),
			profileEntriesToClean = plan.ProfileEntriesToClean.Select(item => new
			{
				profileId = CliProjections.FormatId(item.ProfileId),
				item.ProfileName,
				nodeId = CliProjections.FormatId(item.NodeId),
				item.LoadOrder,
			}).ToArray(),
			physicalPaths = plan.PhysicalRelativePaths.Select(item => new
			{
				item.RelativePath,
				nodeIds = item.NodeIds.Select(CliProjections.FormatId).ToArray(),
				item.IsSafeRelativePath,
			}).ToArray(),
			blockers = plan.Blockers.Select(item => new
			{
				item.Code,
				severity = item.Severity.ToString().ToLowerInvariant(),
				item.Message,
				relatedNodeIds = item.RelatedNodeIds.Select(CliProjections.FormatId).ToArray(),
				item.RelativePaths,
			}).ToArray(),
		};

	private static object CreateDeletionExecutionProjection(CliModDeletionExecutionResult result)
		=> new
		{
			status = result.Status.ToString().ToLowerInvariant(),
			plan = CreateDeletionPlanProjection(result.Plan),
			appliedPlan = result.AppliedPlan is null ? null : CreateDeletionPlanProjection(result.AppliedPlan),
			removedNodeIds = result.RemovedNodeIds.Select(CliProjections.FormatId).ToArray(),
			failedNodeIds = result.FailedNodeIds.Select(CliProjections.FormatId).ToArray(),
			skippedNodeIds = result.SkippedNodeIds.Select(CliProjections.FormatId).ToArray(),
			storageResults = result.StorageResults.Select(item => new
			{
				item.RelativePath,
				state = item.State.ToString().ToLowerInvariant(),
				item.Detail,
				canRemoveLibraryNode = item.CanRemoveLibraryNode,
			}).ToArray(),
			optionActivationCleanup = result.OptionActivationCleanup is null ? null : new
			{
				result.OptionActivationCleanup.RemovedOptionRecordCount,
				result.OptionActivationCleanup.RemovedHostRelationshipCount,
				result.OptionActivationCleanup.Changed,
			},
		};


	private static object CreateModDeletionPlanDocumentProjection(CliModDeletionPlanDocument document)
		=> new
		{
			document.Schema,
			document.Version,
			document.CreatedUtc,
			document.InputFingerprint,
			isReady = document.IsReady,
			request = new
			{
				nodeIds = document.Request.NodeIds,
				scope = document.Request.Scope.ToString().ToLowerInvariant(),
			},
			target = document.Target,
			deletion = CreateDeletionPlanProjection(document.Deletion),
			inputs = document.Inputs,
			diagnostics = document.Diagnostics,
		};

	private static object CreateModDeletionValidationProjection(CliModDeletionValidationResult validation)
		=> new
		{
			isValid = validation.IsValid,
			requestedInputFingerprint = validation.Document.InputFingerprint,
			recomputedInputFingerprint = validation.Current?.Document.InputFingerprint,
			current = validation.Current is null ? null : CreateModDeletionPlanDocumentProjection(validation.Current.Document),
			diagnostics = validation.Diagnostics,
		};

	private static object CreateModDeletionApplyProjection(CliModDeletionApplyResult execution)
		=> new
		{
			execution.Success,
			deletion = execution.Deletion is null ? null : CreateDeletionExecutionProjection(execution.Deletion),
			diagnostics = execution.Diagnostics,
			deployment = "not-performed",
		};

	private static string FormatImportValidation(CliImportValidationResult validation)
	{
		var status = validation.IsValid ? "导入验证通过。" : "导入验证未通过。";
		var issues = validation.Issues.Count == 0
			? "无阻断项。"
			: string.Join(Environment.NewLine, validation.Issues.Select(issue => $"- [{issue.Code}] {issue.Message}"));
		return $"{status}{Environment.NewLine}目标 Mod 库：{validation.Target.LibraryRoot ?? "（未确定）"}{Environment.NewLine}{issues}";
	}

	private static string FormatDeploymentPlan(CliDeploymentPlanDocument document, string outputPath)
	{
		var blocking = document.Diagnostics.Count(diagnostic => diagnostic.Blocking);
		return string.Join(Environment.NewLine,
		[
			$"已导出部署计划：{outputPath}",
			$"配置：{document.Profile.Name}；有效条目：{document.Profile.EffectiveEntryIds.Count}",
			$"Patch：{document.Patches.Count}；外部文件：{document.ExternalFiles.Count}；Lua 合成：{(document.Lua.RequiresMaterialization ? "需要" : "不需要")}",
			$"当前归属：{document.Ownership.Status}；阻断诊断：{blocking}",
		]);
	}

	private static string FormatDeactivationPlan(CliDeactivationPlanDocument document, string outputPath)
	{
		var blocking = document.Diagnostics.Count(diagnostic => diagnostic.Blocking);
		return string.Join(Environment.NewLine,
		[
			$"已导出停用计划：{outputPath}",
			$"将移除 Patch：{document.Patches.Count}；外部文件：{document.ExternalFiles.Count}",
			$"当前归属：{document.Ownership.Status}；阻断诊断：{blocking}",
		]);
	}

	private static string FormatDeploymentValidation(CliDeploymentValidationResult validation)
	{
		var status = validation.IsValid ? "部署验证通过。" : "部署验证未通过。";
		var issues = validation.Diagnostics.Count == 0
			? "无诊断。"
			: string.Join(Environment.NewLine, validation.Diagnostics.Select(diagnostic => $"- [{diagnostic.Code}] {diagnostic.Message}"));
		return $"{status}{Environment.NewLine}计划：{validation.Document.PlanId}{Environment.NewLine}{issues}";
	}

	private static string FormatDeactivationValidation(CliDeactivationValidationResult validation)
	{
		var status = validation.IsValid ? "停用验证通过。" : "停用验证未通过。";
		var issues = validation.Diagnostics.Count == 0
			? "无诊断。"
			: string.Join(Environment.NewLine, validation.Diagnostics.Select(diagnostic => $"- [{diagnostic.Code}] {diagnostic.Message}"));
		return $"{status}{Environment.NewLine}计划：{validation.Document.PlanId}{Environment.NewLine}{issues}";
	}

	private static string FormatPatchResourceRepackagingInspection(CliPatchResourceRepackagingPlanDocument document)
	{
		var conflicts = document.Candidates.Count(candidate => candidate.IsConflict);
		return $"Patch 资源扫描完成：来源 Mod {document.SourceNodeIds.Count} 个；Patch 组 {document.PatchGroups.Count} 个；资源变体 {document.Candidates.Count} 个；冲突变体 {conflicts} 个。";
	}

	private static string FormatPatchResourceRepackagingPlan(CliPatchResourceRepackagingPlanDocument document, string outputPath)
	{
		var blocking = document.Diagnostics.Count(diagnostic => diagnostic.Blocking);
		return string.Join(Environment.NewLine,
		[
			$"已导出 Patch 资源重打包计划：{outputPath}",
			$"来源 Mod：{document.SourceNodeIds.Count}；Patch 组：{document.PatchGroups.Count}；候选变体：{document.Candidates.Count}；已默认选择：{document.Selections.Count}",
			$"阻断诊断：{blocking}。请审阅或编辑 selections 后执行 validate。",
		]);
	}

	private static string FormatPatchResourceRepackagingValidation(CliPatchResourceRepackagingValidationResult validation)
	{
		var status = validation.IsValid ? "Patch 资源重打包验证通过。" : "Patch 资源重打包验证未通过。";
		var issues = validation.Diagnostics.Count == 0
			? "无诊断。"
			: string.Join(Environment.NewLine, validation.Diagnostics.Select(diagnostic => $"- [{diagnostic.Code}] {diagnostic.Message}"));
		return $"{status}{Environment.NewLine}已解析选择：{validation.ResolvedSelections.Count}{Environment.NewLine}{issues}";
	}

	private static string FormatPatchResourceRepackagingExecution(CliPatchResourceRepackagingExecutionResult execution)
	{
		if (execution.Success)
			return $"Patch 资源重打包完成：{execution.SelectedAssetCount} 个 AssetKey；输出：{execution.OutputDirectory}";
		var blocking = execution.Diagnostics.Where(diagnostic => diagnostic.Blocking).Take(5).ToArray();
		return blocking.Length == 0
			? "Patch 资源重打包未完成；请查看 JSON 结果或日志。"
			: $"Patch 资源重打包被拒绝：{string.Join("；", blocking.Select(diagnostic => $"[{diagnostic.Code}] {diagnostic.Message}"))}";
	}

	private static string FormatHelmetMergeInspection(CliHelmetToArmorMergePlanDocument document)
	{
		var sharedArmor = document.Candidates.Count(candidate => candidate.IsSharedArmorTarget);
		var sharedHelmet = document.Candidates.Count(candidate => candidate.IsSharedHelmetTarget);
		return $"头盔合并检查：来源 Mod {document.Sources.Count}；候选模型集合 {document.Candidates.Count}；默认选择 {document.Selections.Count}；共享胸部 {sharedArmor}；共享头盔 {sharedHelmet}。";
	}

	private static string FormatHelmetMergePlan(CliHelmetToArmorMergePlanDocument document, string outputPath)
	{
		var blocking = document.Diagnostics.Count(diagnostic => diagnostic.Blocking);
		return string.Join(Environment.NewLine,
		[
			$"已导出头盔合并计划：{outputPath}",
			$"来源 Mod：{document.Sources.Count}；模型集合：{document.Candidates.Count}；默认选择：{document.Selections.Count}",
			$"阻断诊断：{blocking}。请审阅共享影响与 selections 后执行 validate。",
		]);
	}

	private static string FormatHelmetMergeValidation(CliHelmetToArmorMergeValidationResult validation)
	{
		var status = validation.IsValid ? "头盔合并验证通过。" : "头盔合并验证未通过。";
		var issues = validation.Diagnostics.Count == 0
			? "无诊断。"
			: string.Join(Environment.NewLine, validation.Diagnostics.Select(diagnostic => $"- [{diagnostic.Code}] {diagnostic.Message}"));
		return $"{status}{Environment.NewLine}已解析来源：{validation.ResolvedSelections.Count}；模型集合：{validation.ResolvedSelections.Sum(pair => pair.Value.Count)}{Environment.NewLine}{issues}";
	}

	private static string FormatHelmetMergeExecution(CliHelmetToArmorMergeExecutionResult execution)
	{
		if (execution.Success)
		{
			var merged = execution.Sources.Sum(source => source.MergedArmorUnitCount);
			var hidden = execution.Sources.Sum(source => source.HiddenHelmetUnitCount);
			return $"头盔合并完成：来源 {execution.Sources.Count}；胸部 Unit {merged}；隐藏头盔 Unit {hidden}；输出：{execution.OutputDirectory}";
		}
		var blocking = execution.Diagnostics.Where(diagnostic => diagnostic.Blocking).Take(5).ToArray();
		return blocking.Length == 0
			? "头盔合并未完成；未发布任何输出，请查看 JSON 结果或日志。"
			: $"头盔合并被拒绝或失败：{string.Join("；", blocking.Select(diagnostic => $"[{diagnostic.Code}] {diagnostic.Message}"))}";
	}

	private static string FormatCrossArmorInspection(CliCrossArmorTransferPlanDocument document)
		=> $"跨护甲检查：来源 {document.Source.ModName}；来源装备 {document.Source.SourceCandidates.Count}；目标装备 {document.TargetCandidates.Count}；当前已选目标 {document.Request.SelectedTargetArchiveIds.Count}；映射 {document.Plan.Mappings.Count}。";

	private static string FormatArmorNormalizationInspection(CliArmorNormalizationPlanDocument document) => $"护甲规整检查：来源 {document.SourceModName}；护甲 {document.Armors.Count}；阻断诊断 {document.Diagnostics.Count(d => d.Blocking)}。";
	private static string FormatArmorNormalizationPlan(CliArmorNormalizationPlanDocument document, string outputPath) => $"已导出护甲规整计划：{outputPath}{Environment.NewLine}护甲 {document.Armors.Count}；阻断诊断 {document.Diagnostics.Count(d => d.Blocking)}。";
	private static string FormatArmorNormalizationValidation(CliArmorNormalizationValidationResult validation) => $"{(validation.IsValid ? "护甲规整验证通过。" : "护甲规整验证未通过。")}{Environment.NewLine}{string.Join(Environment.NewLine, validation.Diagnostics.Select(d => $"- [{d.Code}] {d.Message}"))}";

	private static string FormatCrossArmorPlan(CliCrossArmorTransferPlanDocument document, string outputPath)
	{
		var blocking = document.Diagnostics.Count(diagnostic => diagnostic.Blocking);
		return string.Join(Environment.NewLine,
		[
			$"已导出跨护甲计划：{outputPath}",
			$"来源：{document.Source.ModName}；来源装备：{document.Source.SourceCandidates.Count}；目标装备：{document.TargetCandidates.Count}；当前目标：{document.Request.SelectedTargetArchiveIds.Count}",
			$"映射：{document.Plan.Mappings.Count}；预计替换：{document.Plan.Mappings.Count(mapping => mapping.WillReplace)}；预计隐藏：{document.Plan.Mappings.Count(mapping => !mapping.WillReplace)}；阻断诊断：{blocking}。",
			"请仅编辑 request 中已列出的 ArchiveId/AssetKey 选择，再执行 validate。",
		]);
	}

	private static string FormatCrossArmorValidation(CliCrossArmorTransferValidationResult validation)
	{
		var status = validation.IsValid ? "跨护甲验证通过。" : "跨护甲验证未通过。";
		var issues = validation.Diagnostics.Count == 0
			? "无诊断。"
			: string.Join(Environment.NewLine, validation.Diagnostics.Select(diagnostic => $"- [{diagnostic.Code}] {diagnostic.Message}"));
		return $"{status}{Environment.NewLine}当前映射：{validation.Current?.Document.Plan.Mappings.Count ?? 0}；预计替换：{validation.Current?.Document.Plan.Mappings.Count(mapping => mapping.WillReplace) ?? 0}；预计隐藏：{validation.Current?.Document.Plan.Mappings.Count(mapping => !mapping.WillReplace) ?? 0}{Environment.NewLine}{issues}";
	}

	private static string FormatCrossArmorExecution(CliCrossArmorTransferExecutionResult execution)
	{
		if (execution.Success)
			return $"跨护甲候选已生成：Unit {execution.OutputUnitCount}；替换 mesh {execution.ReplacementMeshCount}；极小化 mesh {execution.MinifiedMeshCount}；输出：{execution.OutputDirectory}";
		var blocking = execution.Diagnostics.Where(diagnostic => diagnostic.Blocking).Take(5).ToArray();
		return blocking.Length == 0
			? "跨护甲候选未完成；未发布任何输出，请查看 JSON 结果或日志。"
			: $"跨护甲候选被拒绝或失败：{string.Join("；", blocking.Select(diagnostic => $"[{diagnostic.Code}] {diagnostic.Message}"))}";
	}





	private static string FormatGameDataIndex(CliGameDataIndexInspection inspection)
	{
		if (inspection.IsReady && inspection.StoredFingerprint is { } fingerprint)
			return $"GameData 资产索引可用：Archive {fingerprint.ArchivesIndexed}/{fingerprint.ArchivesTotal}；AssetKey {fingerprint.AssetKeysTotal}。";
		var blocking = inspection.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Blocking);
		return blocking is null
			? "GameData 资产索引不可用。"
			: $"GameData 资产索引不可用：[{blocking.Code}] {blocking.Message}";
	}

	private static string FormatGameDataIndexMaintenanceInspection(CliGameDataIndexPlanDocument document)
		=> $"GameData 索引维护检查：基础索引={document.Inputs.BaseIndexState}；Armor / Helmet Unit 部位事实={(document.Inputs.AdvancedEquipmentFactsCurrent ? "当前" : "缺失或过期")}；可选 archivehashes={(document.Inputs.ArchiveHashes.Exists ? "已提供" : "未提供")}。";

	private static string FormatGameDataIndexMaintenancePlan(CliGameDataIndexPlanDocument document, string outputPath)
	{
		var blocking = document.Diagnostics.Count(diagnostic => diagnostic.Blocking);
		return string.Join(Environment.NewLine,
		[
			$"已导出 GameData 索引计划：{outputPath}",
			$"操作：{document.Request.Operation}；基础索引：{document.Inputs.BaseIndexState}；高级 Unit 部位事实：{(document.Inputs.AdvancedEquipmentFactsCurrent ? "当前" : "缺失或过期")}",
			$"阻断诊断：{blocking}。validate 通过后，apply 才会写入管理器的索引数据库与派生缓存。",
		]);
	}

	private static string FormatGameDataIndexMaintenanceValidation(CliGameDataIndexPlanValidationResult validation)
	{
		var status = validation.IsValid ? "GameData 索引计划验证通过。" : "GameData 索引计划验证未通过。";
		var issues = validation.Diagnostics.Count == 0
			? "无诊断。"
			: string.Join(Environment.NewLine, validation.Diagnostics.Select(diagnostic => $"- [{diagnostic.Code}] {diagnostic.Message}"));
		return $"{status}{Environment.NewLine}{issues}";
	}

	private static string FormatGameDataIndexMaintenanceExecution(CliGameDataIndexExecutionResult execution)
	{
		if (execution.Success)
			return $"GameData 索引操作完成：{execution.Operation}；基础索引当前={execution.BaseIndexCurrent}；Armor / Helmet Unit 部位事实当前={execution.AdvancedEquipmentFactsCurrent}。";
		var blocking = execution.Diagnostics.Where(diagnostic => diagnostic.Blocking).Take(5).ToArray();
		return blocking.Length == 0
			? "GameData 索引操作未完成；请查看 JSON 结果或日志。"
			: $"GameData 索引操作被拒绝或失败：{string.Join("；", blocking.Select(diagnostic => $"[{diagnostic.Code}] {diagnostic.Message}"))}";
	}

	private static string FormatAssetMetadataInspection(CliAssetMetadataInspection inspection)
	{
		var files = inspection.Local.Files.Count(file => file.Exists);
		return inspection.IsReady
			? $"在线资产元数据缓存可用：{files}/{inspection.Local.Files.Count} 个文件；来源：{inspection.Local.ManifestSource ?? inspection.EffectiveRepository}。"
			: $"在线资产元数据缓存尚未就绪：{files}/{inspection.Local.Files.Count} 个文件；请执行 assets metadata plan → validate → apply。";
	}

	private static string FormatAssetMetadataPlan(CliAssetMetadataPlanDocument document, string outputPath)
	{
		var blocking = document.Diagnostics.Count(diagnostic => diagnostic.Blocking);
		return string.Join(Environment.NewLine,
		[
			$"已导出在线资产元数据计划：{outputPath}",
			$"来源：{document.Staging.RepositoryRawBaseUrl}；暂存：{document.Request.StagingRootDirectory}",
			$"暂存文件：{document.Staging.Snapshot.Files.Count(file => file.Exists)}/{document.Staging.Snapshot.Files.Count}；阻断诊断：{blocking}。",
			"远端内容已在计划阶段下载并固定；validate/apply 不会再次联网。",
		]);
	}

	private static string FormatAssetMetadataValidation(CliAssetMetadataPlanValidationResult validation)
	{
		var status = validation.IsValid ? "在线资产元数据计划验证通过。" : "在线资产元数据计划验证未通过。";
		var issues = validation.Diagnostics.Count == 0
			? "无诊断。"
			: string.Join(Environment.NewLine, validation.Diagnostics.Select(diagnostic => $"- [{diagnostic.Code}] {diagnostic.Message}"));
		return $"{status}{Environment.NewLine}{issues}";
	}

	private static string FormatAssetMetadataExecution(CliAssetMetadataExecutionResult execution)
	{
		if (execution.Success)
			return $"在线资产元数据已更新：{execution.Local?.Files.Count(file => file.Exists) ?? 0} 个文件；设置检查时间已同步。";
		var blocking = execution.Diagnostics.Where(diagnostic => diagnostic.Blocking).Take(5).ToArray();
		return blocking.Length == 0
			? "在线资产元数据未完成；请查看 JSON 结果或日志。"
			: $"在线资产元数据更新被拒绝或失败：{string.Join("；", blocking.Select(diagnostic => $"[{diagnostic.Code}] {diagnostic.Message}"))}";
	}

	private static string FormatGameDataArchiveList(CliGameDataArchiveListInspection inspection)
		=> inspection.IsReady
			? $"GameData archive 列表：{inspection.Archives.Count} 个。"
			: $"GameData archive 列表未完全可用：{inspection.Archives.Count} 个已读取条目；请查看诊断。";

	private static string FormatGameDataArchiveDetails(CliGameDataArchiveDetailsInspection inspection)
		=> inspection.Archive is { } archive
			? $"GameData archive：{archive.Summary.DisplayName} / {archive.Summary.PackageName}；AssetKey {archive.Assets.Count}。"
			: $"未能读取指定的 GameData archive；请查看诊断。";

	private static string FormatGameDataAssetLookup(CliGameDataAssetLookupInspection inspection)
	{
		var found = inspection.Matches.Count(match => match.Found);
		return inspection.IsReady
			? $"GameData AssetKey 查询：{inspection.Matches.Count} 个键；命中 archive {found} 个。"
			: $"GameData AssetKey 查询未完全可用；请查看诊断。";
	}

	private static string FormatGameDataExtractList(CliGameDataExtractListInspection inspection)
	{
		if (!inspection.IsReady)
			return $"未能直读游戏数据包；请查看诊断：{DescribeBlockingDiagnostics(inspection.Diagnostics)}";
		var lines = new List<string>
		{
			$"游戏数据目录：{inspection.GameDataDirectory}",
			$"匹配资产：{inspection.Assets.Count} 个（已按归档、类型、FileID 排序）",
		};
		const int previewLimit = 200;
		lines.AddRange(inspection.Assets.Take(previewLimit).Select(asset =>
			$"  {asset.TypeName}  type={asset.TypeId}  file={asset.FileId}  {asset.TotalSize} 字节  archive={asset.ArchiveId}"));
		if (inspection.Assets.Count > previewLimit)
			lines.Add($"  …… 其余 {inspection.Assets.Count - previewLimit} 条请使用 --limit/--cursor 分页或 --json 查看。");
		return string.Join(Environment.NewLine, lines);
	}

	private static string FormatGameDataExtractAsset(CliGameDataExtractAssetInspection inspection)
	{
		if (inspection.Asset is not { } asset)
			return $"未能读取该资产；请查看诊断：{DescribeBlockingDiagnostics(inspection.Diagnostics)}";
		var lines = new List<string>
		{
			$"资产：{asset.TypeName}  type={asset.TypeId}  file={asset.FileId}",
			$"归档：{asset.ArchiveId}；总大小 {asset.TotalSize} 字节（toc {asset.TocDataSize} / stream {asset.StreamSize} / gpu {asset.GpuResourceSize}）",
		};
		if (inspection.Files.Count == 0)
			lines.Add("未写出文件（show 只读取元数据；如需提取请使用 gamedata extract asset --output <目录>）。");
		else
			lines.AddRange(inspection.Files.Select(file => $"已写出 [{file.Part}] {file.Path}（{file.Size} 字节）"));
		return string.Join(Environment.NewLine, lines);
	}

	private static string FormatGameDataExtractArchive(CliGameDataExtractArchiveInspection inspection)
	{
		if (!inspection.IsReady)
			return $"未能提取归档；请查看诊断：{DescribeBlockingDiagnostics(inspection.Diagnostics)}";
		return string.Join(Environment.NewLine,
		[
			$"已提取归档：{inspection.RequestedArchiveId}",
			$"输出目录：{inspection.OutputDirectory}",
			$"资产 {inspection.AssetCount} 个；文件 {inspection.FileCount} 个；共 {inspection.TotalBytes} 字节。",
			$"清单：{inspection.ManifestPath}",
		]);
	}

	private static string DescribeBlockingDiagnostics(IReadOnlyList<CliGameDataDiagnostic> diagnostics)
	{
		var blocking = diagnostics.Where(diagnostic => diagnostic.Blocking).Take(5).ToArray();
		return blocking.Length == 0
			? "无阻断诊断。"
			: string.Join("；", blocking.Select(diagnostic => $"[{diagnostic.Code}] {diagnostic.Message}"));
	}

	private static string FormatGameDataOverrideStatus(CliGameDataOverrideInspection inspection)
	{
		if (inspection.OverrideGraph is not { } graph) return "无法读取当前 GameData Data-Patch 覆盖图；请查看诊断。";
		var competition = graph.AssetChains.Count(chain => chain.IsCompetition);
		return $"GameData Data-Patch 覆盖图：Patch 组 {graph.PatchGroups.Count}；AssetKey 链 {graph.AssetChains.Count}；竞争 {competition}；可信={inspection.IsTrusted}。";
	}

	private static string FormatGameDataOverrideList(CliGameDataOverrideInspection inspection, bool onlyCompetition)
	{
		if (inspection.OverrideGraph is not { } graph) return "无法读取当前 GameData Data-Patch 覆盖图；请查看诊断。";
		var count = onlyCompetition ? graph.AssetChains.Count(chain => chain.IsCompetition) : graph.AssetChains.Count;
		return $"GameData Data-Patch 覆盖链：{count} 条{(onlyCompetition ? "（仅竞争）" : string.Empty)}；可信={inspection.IsTrusted}。";
	}

	private static string FormatGameDataOverrideShow(CliGameDataOverrideInspection inspection, AssetKey key)
	{
		var chain = inspection.OverrideGraph?.AssetChains.FirstOrDefault(candidate => candidate.AssetKey == key);
		return chain is null
			? $"当前 Data-Patch 覆盖图中未找到 AssetKey 0x{key.TypeId:x16}:0x{key.FileId:x16}。"
			: $"Data-Patch 覆盖链：AssetKey 0x{key.TypeId:x16}:0x{key.FileId:x16}；条目 {chain.Entries.Count}；竞争={chain.IsCompetition}；可信={inspection.IsTrusted}。";
	}

	private static string FormatGameDataBrowser(CliGameDataBrowserInspection inspection)
	{
		if (inspection.Browser is not { } browser) return "无法构建 GameData 浏览器；请查看诊断。";
		var effective = browser.Archives.Count(item => item.Overlay.HasEffectiveReplacement);
		var competitions = browser.Archives.Count(item => item.Overlay.HasCompetition);
		return $"GameData 浏览器：archive {browser.Archives.Count}；已生效替换 {effective}；竞争 archive {competitions}。";
	}

	private static string FormatBatchPatchRepairInspection(CliBatchPatchRepairPlanDocument document)
		=> $"批量 Patch 修复检查：Mod {document.Mods.Count}；确认过时 {document.Mods.Count(mod => mod.IsOutdated)}；默认选择 {document.SelectedNodeIds.Count}；当前可尝试 Canonical 重构 {document.Mods.Count(mod => mod.CanAttemptGenerate)}。不会写入来源或 Mod 库。";

	private static string FormatBatchPatchRepairPlan(CliBatchPatchRepairPlanDocument document, string outputPath)
	{
		var blocking = document.Diagnostics.Count(diagnostic => diagnostic.Blocking)
			+ document.Mods.Sum(mod => mod.Diagnostics.Count(diagnostic => diagnostic.Blocking));
		return string.Join(Environment.NewLine,
		[
			$"已导出批量 Patch 修复计划：{outputPath}",
			$"范围：Mod {document.Mods.Count}；确认过时 {document.Mods.Count(mod => mod.IsOutdated)}；默认选择 {document.SelectedNodeIds.Count}；当前可尝试 Canonical 重构 {document.Mods.Count(mod => mod.CanAttemptGenerate)}。",
			$"阻断诊断：{blocking}。可在计划中仅修改 selected，随后运行 validate；apply 会备份并原地替换已选来源 Patch。",
		]);
	}

	private static string FormatBatchPatchRepairValidation(CliBatchPatchRepairValidationResult validation)
	{
		var status = validation.IsValid ? "批量 Patch 修复验证通过。" : "批量 Patch 修复验证未通过。";
		var issues = validation.Diagnostics.Count == 0
			? "无诊断。"
			: string.Join(Environment.NewLine, validation.Diagnostics.Select(diagnostic => $"- [{diagnostic.Code}] {diagnostic.Message}"));
		return $"{status}{Environment.NewLine}{issues}";
	}

	private static string FormatBatchPatchRepairExecution(CliBatchPatchRepairExecutionResult execution)
	{
		if (execution.Success)
		{
			return $"批量 Patch 修复完成：选择 {execution.SelectedModCount}；已修复 {execution.RepairedModCount}；跳过 {execution.SkippedModCount}；活动 Overwrite 回建 {execution.Overwrites.Count} 个；备份：{execution.BackupDirectory}";
		}
		var blocking = execution.Diagnostics.Where(diagnostic => diagnostic.Blocking).Take(5).ToArray();
		return blocking.Length == 0
			? $"批量 Patch 修复未完整完成：已修复 {execution.RepairedModCount}；失败 {execution.FailedModCount}；请查看 JSON 结果与备份清单。"
			: $"批量 Patch 修复未完整完成：{string.Join("；", blocking.Select(diagnostic => $"[{diagnostic.Code}] {diagnostic.Message}"))}";
	}

	private static string FormatSameKeyInspection(CliSameKeyReconstructionInspection inspection)
	{
		if (inspection.SelectedSourcePatchFileName is null)
			return $"Same-key 来源检查：{inspection.SourceModName}；可用 Patch：{inspection.AvailableSourcePatchFileNames.Count}。请明确选择一个 base Patch 文件名后再生成计划。";
		var summary = inspection.Summary;
		return $"Same-key 来源检查：{inspection.SourceModName} / {inspection.SelectedSourcePatchFileName}；Unit：{summary?.SourceUnitCount ?? 0}；可尝试生成：{(summary?.CanAttemptGenerate == true ? "是" : "否")}。";
	}

	private static string FormatSameKeyPlan(CliSameKeyReconstructionPlanDocument document, string outputPath)
	{
		var summary = document.Inspection.Summary;
		var blocking = document.Inspection.Diagnostics.Count(diagnostic => diagnostic.Blocking);
		return string.Join(Environment.NewLine,
		[
			$"已导出 Same-key 重构计划：{outputPath}",
			$"来源：{document.Inspection.SourceModName} / {document.Request.SourcePatchFileName}；Unit：{summary?.SourceUnitCount ?? 0}；可替换：{summary?.ReplacementUnitCount ?? 0}；极小化：{summary?.MinifyOnlyUnitCount ?? 0}",
			$"阻断诊断：{blocking}。仅当 validate 通过后，apply 才会输出新的独立候选 Patch。",
		]);
	}

	private static string FormatSameKeyValidation(CliSameKeyReconstructionValidationResult validation)
	{
		var status = validation.IsValid ? "Same-key 重构验证通过。" : "Same-key 重构验证未通过。";
		var issues = validation.Diagnostics.Count == 0
			? "无诊断。"
			: string.Join(Environment.NewLine, validation.Diagnostics.Select(diagnostic => $"- [{diagnostic.Code}] {diagnostic.Message}"));
		return $"{status}{Environment.NewLine}{issues}";
	}

	private static string FormatSameKeyExecution(CliSameKeyReconstructionExecutionResult execution)
	{
		if (execution.Success)
		{
			return $"Same-key 重构完成：Unit {execution.OutputUnitCount}；替换 mesh {execution.ReplacementMeshCount}；极小化 mesh {execution.MinifiedMeshCount}；输出：{execution.OutputDirectory}";
		}
		var blocking = execution.Diagnostics.Where(diagnostic => diagnostic.Blocking).Take(5).ToArray();
		return blocking.Length == 0
			? "Same-key 重构未完成；请查看 JSON 结果或报告。"
			: $"Same-key 重构被拒绝或失败：{string.Join("；", blocking.Select(diagnostic => $"[{diagnostic.Code}] {diagnostic.Message}"))}";
	}

	private static string FormatDeploymentExecution(CliDeploymentExecutionResult execution)
	{
		var errors = execution.Diagnostics.Where(diagnostic => diagnostic.Blocking).ToArray();
		if (execution.Success)
		{
			var patchCount = execution.ApplyResult?.Operations.Count(operation => operation.Operation.Kind == ApplyOperationKind.DeployPatch && operation.Success) ?? 0;
			return $"部署完成：{patchCount} 个 Patch 操作成功；方式：{execution.DeploymentMethod ?? "未知"}。";
		}
		return errors.Length == 0
			? "部署未完成；请查看 JSON 结果或日志。"
			: $"部署被拒绝或失败：{string.Join("；", errors.Take(5).Select(error => $"[{error.Code}] {error.Message}"))}";
	}

	private static string FormatImportExecution(
		ModImportExecutionResult result,
		string libraryRoot,
		CliImportProfileAddition? profileAddition)
		=> $"已导入：{result.SourceDisplayName}{Environment.NewLine}目标 Mod 库：{libraryRoot}{Environment.NewLine}新增 Mod：{result.AddedNodeIds.Count}；更新 Mod：{result.ChangedNodeIds.Count}；初始化选项状态：{result.InitializedOptionActivationCount}。"
			+ (result.HasOptionPathConflicts
				? $"{Environment.NewLine}检测到选项目录冲突：仅共享 Patch 内容未默认选择；其余选项已按通常规则初始化。"
				: string.Empty)
			+ (result.CacheInvalidationStatus == ImportCacheInvalidationStatus.Completed
				? string.Empty
				: $"{Environment.NewLine}缓存失效状态：{result.CacheInvalidationStatus}；失败节点：{result.CacheInvalidationFailedNodeIds.Count}。可在下次管理器同步时重试。")
			+ (profileAddition is null
				? string.Empty
				: $"{Environment.NewLine}已加入配置：{profileAddition.ProfileName}；新增 {profileAddition.AddedNodeIds.Count} 个可部署 Mod，跳过 {profileAddition.SkippedNodeIds.Count} 个非配置条目。")
			+ $"{Environment.NewLine}未自动部署。";

	private static string FormatDeletionPlan(SafeModDeletionPlan plan)
	{
		var headings = new List<string>
		{
			$"删除预览：计划移除 {plan.LibraryNodeRemovals.Count} 个 Mod 节点。",
			$"范围：{(plan.Scope == SafeModDeletionScope.WithUnsharedOptions ? "所选节点及无共享选项后代" : "仅所选节点")}。",
		};
		if (plan.PreservedSharedOptions.Count > 0)
			headings.Add($"将保留 {plan.PreservedSharedOptions.Count} 个仍有其它主体的共享选项。");
		if (plan.Blockers.Count > 0)
			headings.AddRange(plan.Blockers.Select(item => $"- [{item.Code}] {item.Message}"));
		else headings.Add("可执行：未发现阻断项。执行仍需 --confirm，且不会自动部署。");
		return string.Join(Environment.NewLine, headings);
	}

	private static string FormatDeletionExecution(CliModDeletionExecutionResult result)
	{
		return result.Status switch
		{
			CliModDeletionStatus.Blocked => $"删除被安全规则阻断：{string.Join("；", result.Plan.Blockers.Where(item => item.Severity == SafeModDeletionBlockerSeverity.Blocking).Select(item => item.Code))}",
			CliModDeletionStatus.StorageNotRemoved => "没有任何目标 Mod 存储目录被安全删除；库记录未改动。请查看 storageResults。",
			CliModDeletionStatus.PostCommitIncomplete => $"部分删除已提交，但后续状态清理未完成：{result.PostCommitError ?? "请查看 JSON 结果。"}",
			_ => $"已删除 {result.RemovedNodeIds.Count} 个 Mod 节点；失败 {result.FailedNodeIds.Count} 个，跳过 {result.SkippedNodeIds.Count} 个。未自动部署。",
		};
	}

	private static string FormatModDeletionPlanDocument(CliModDeletionPlanDocument document, string outputPath)
	{
		var blocking = document.Diagnostics.Where(diagnostic => diagnostic.Blocking).ToArray();
		return string.Join(Environment.NewLine,
		[
			$"已导出删除计划：{outputPath}",
			$"请求删除：{document.Request.NodeIds.Count} 个 Mod；实际节点：{document.Deletion.LibraryNodeRemovals.Count}；物理目录：{document.Inputs.Storage.Count}。",
			$"范围：{(document.Request.Scope == SafeModDeletionScope.WithUnsharedOptions ? "包含无共享选项后代" : "仅所选节点")}；阻断项：{blocking.Length}。",
			blocking.Length == 0 ? "计划可执行；仍需 validate 后再 apply --confirm。" : string.Join(Environment.NewLine, blocking.Take(5).Select(item => $"- [{item.Code}] {item.Message}")),
		]);
	}

	private static string FormatModDeletionValidation(CliModDeletionValidationResult validation)
	{
		var status = validation.IsValid ? "删除计划验证通过。" : "删除计划验证未通过。";
		var diagnostics = validation.Diagnostics.Count == 0
			? "无诊断。"
			: string.Join(Environment.NewLine, validation.Diagnostics.Select(item => $"- [{item.Code}] {item.Message}"));
		return $"{status}{Environment.NewLine}{diagnostics}";
	}

	private static string FormatModDeletionApply(CliModDeletionApplyResult execution)
	{
		if (execution.Success && execution.Deletion is not null)
			return FormatDeletionExecution(execution.Deletion);
		var errors = execution.Diagnostics.Where(item => item.Blocking).Take(5).ToArray();
		return errors.Length == 0
			? "删除计划未完成；请查看 JSON 结果。"
			: $"删除计划被拒绝或失败：{string.Join("；", errors.Select(item => $"[{item.Code}] {item.Message}"))}";
	}

	private const string HelpText = """
HD2 Mod Manager 命令行

用法：
	  hd2mod capabilities --json
	  hd2mod library cleanup --manager-root <管理器目录> --library <Mod库目录> --confirm --json
	  hd2mod library adopt --manager-root <管理器目录> --library <Mod库目录> [--confirm] --json
	  hd2mod doctor --manager-root <管理器目录> --library <Mod库目录> --json
	  hd2mod status --manager-root <管理器目录> --json
	  hd2mod game locate [--manager-root <管理器目录>] --json
	  hd2mod custom-model inspect <Mod GUID> --manager-root <管理器目录> --library <Mod库目录> --game-data <游戏data目录> --json
	  hd2mod custom-model convert <Mod GUID> <来源Archive[,头盔Archive]> <素体名称> --manager-root <管理器目录> --library <Mod库目录> --game-data <游戏data目录> --output <输出根目录> --confirm --json
	  hd2mod armor-registry status [--registry-root <协议目录>] --json
	  hd2mod armor-registry show [--registry-root <协议目录>] --json
	  hd2mod armor-registry plan armor-registry-spec.json [--registry-root <协议目录>] --output armor-registry-plan.json --json
	  hd2mod armor-registry validate --plan armor-registry-plan.json [--registry-root <协议目录>] --json
	  hd2mod armor-registry apply --plan armor-registry-plan.json [--registry-root <协议目录>] --confirm --json
	  hd2mod wardrobe sections <patch_0> --output sections.json [--overwrite] --json
	  hd2mod wardrobe compile wardrobe-spec.json --output wardrobe.masks [--sections sections.json] [--overwrite] --json
	  hd2mod wardrobe validate --file wardrobe.masks --sections sections.json --json
	  hd2mod wardrobe project --library <Mod库目录> [--registry-root <协议目录>] [--sections <文件或目录>] --output wardrobe.masks --json
	  hd2mod assets metadata inspect --manager-root <管理器目录> --json
	  hd2mod assets metadata plan [https://raw.githubusercontent.com/.../branch] --manager-root <管理器目录> --output asset-metadata-plan.json --json
	  hd2mod assets metadata validate --plan asset-metadata-plan.json --manager-root <管理器目录> --json
	  hd2mod assets metadata apply --plan asset-metadata-plan.json --manager-root <管理器目录> --confirm --json
	  hd2mod gamedata status --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod gamedata archive list --manager-root <管理器目录> --game-data <游戏data或副本目录> [--limit <1-500>] [--cursor <cursor>] --json
	  hd2mod gamedata archive show <archive ID> --manager-root <管理器目录> --game-data <游戏data或副本目录> [--with-effective] [--limit <1-500>] [--cursor <cursor>] --json
	  hd2mod gamedata asset find <TypeID十六进制> <FileID十六进制> [...] --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod gamedata override status --game-data <游戏data或副本目录> --json
	  hd2mod gamedata override list --game-data <游戏data或副本目录> [--only-competition] [--limit <1-500>] [--cursor <cursor>] --json
	  hd2mod gamedata override show <TypeID十六进制> <FileID十六进制> --game-data <游戏data或副本目录> --json
	  hd2mod gamedata deployment inspect --game-data <游戏data或副本目录> --json  （兼容别名：同 override status）
	  hd2mod gamedata browser --manager-root <管理器目录> --library <Mod库目录> --game-data <游戏data或副本目录> [--limit <1-500>] [--cursor <cursor>] --json
	  hd2mod gamedata index inspect --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod gamedata index plan rebuild|units-all|units-missing --manager-root <管理器目录> --game-data <游戏data目录> --output gamedata-index-plan.json --json
	  hd2mod gamedata index validate --plan gamedata-index-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod gamedata index apply --plan gamedata-index-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --confirm --json
	  hd2mod gamedata extract list [<类型名|0x哈希|all>] [<归档ID>] --game-data <游戏data目录> [--limit <1-500>] [--cursor <cursor>] --json
	  hd2mod gamedata extract show <TypeID十六进制> <FileID十六进制> [<归档ID>] --game-data <游戏data目录> --json
	  hd2mod gamedata extract asset <TypeID十六进制> <FileID十六进制> [<归档ID>] --game-data <游戏data目录> --output <输出目录> [--overwrite] --json
	  hd2mod gamedata extract archive <归档ID> --game-data <游戏data目录> --output <输出目录> [--overwrite] --json
	  hd2mod library material-fold plan --manager-root <管理器目录> --library <Mod库目录> --json
	  hd2mod library material-fold apply --manager-root <管理器目录> --library <Mod库目录> --confirm --json
	  hd2mod library family-merge plan --manager-root <管理器目录> --library <Mod库目录> --json
	  hd2mod library family-merge apply --manager-root <管理器目录> --library <Mod库目录> --game-data <游戏data目录> --confirm --json
	  hd2mod library sync inspect --manager-root <管理器目录> --library <Mod库目录> --json
	  hd2mod library sync plan --manager-root <管理器目录> --library <Mod库目录> --output library-sync-plan.json --json
	  hd2mod library sync validate --plan library-sync-plan.json --manager-root <管理器目录> --library <Mod库目录> --json
	  hd2mod library sync apply --plan library-sync-plan.json --manager-root <管理器目录> --library <Mod库目录> --confirm --json
	  hd2mod decoration inspect source <Mod GUID或前缀> --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod decoration show <装饰 Mod GUID或前缀> --manager-root <管理器目录> --json
	  hd2mod decoration package plan <来源 Mod GUID或前缀> --host <目标主体 GUID或前缀> --manager-root <管理器目录> --game-data <游戏data目录> --output decoration-package-plan.json --json
	  hd2mod decoration package validate --plan decoration-package-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod decoration package apply --plan decoration-package-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --output <新的库外且游戏目录外目录> --confirm --json
	  hd2mod decoration edit export <装饰 Mod GUID或前缀> --manager-root <管理器目录> --game-data <游戏data目录> --output decoration-edit-spec.json --json
	  hd2mod decoration edit inspect decoration-edit-spec.json --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod decoration edit plan decoration-edit-spec.json --manager-root <管理器目录> --game-data <游戏data目录> --output decoration-edit-plan.json --json
	  hd2mod decoration edit validate --plan decoration-edit-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod decoration edit apply --plan decoration-edit-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --confirm --json
	  hd2mod mod export plan <根 Mod GUID或前缀> --manager-root <管理器目录> --library <Mod库目录> --output mod-export-plan.json --json
	  hd2mod mod export validate --plan mod-export-plan.json --manager-root <管理器目录> --library <Mod库目录> --json
	  hd2mod mod export apply --plan mod-export-plan.json --manager-root <管理器目录> --library <Mod库目录> --output <导出目录> --confirm --json
	  hd2mod mod list --library <Mod库目录> --json
	  hd2mod mod show <GUID或唯一前缀> --library <Mod库目录> --json
	  hd2mod mod analyze <GUID或唯一前缀> --library <Mod库目录> --json
	  hd2mod mod external inspect <GUID或唯一前缀> --library <Mod库目录> --json
	  hd2mod mod image show <Mod GUID或唯一前缀> --library <Mod库目录> --json
	  hd2mod mod image set <Mod GUID或唯一前缀> <PNG|JPG|JPEG|WEBP|BMP> --manager-root <管理器目录> --confirm --json
	  hd2mod mod image clear <Mod GUID或唯一前缀> --manager-root <管理器目录> --confirm --json
	  hd2mod armor-registry restore --manager-root <管理器目录> --confirm --json
	  hd2mod settings get [<键>] --manager-root <管理器目录> --json
	  hd2mod settings set <键> <值> --manager-root <管理器目录> --confirm --json
	  hd2mod repair index --manager-root <管理器目录> --game-data <游戏 data 目录> --confirm --json
	  hd2mod repair library-snapshot --manager-root <管理器目录> --library <Mod库目录> --confirm --json
	  hd2mod custom-model rename <Mod GUID或前缀> <名字> --manager-root <管理器目录> --json
	  hd2mod mod clone <Mod GUID或前缀> <变体名> --manager-root <管理器目录> --confirm --json
	  hd2mod mod rebuild <Mod GUID或前缀> --manager-root <管理器目录> --confirm --json
	  hd2mod mod material order <Mod GUID或前缀> <patch1,patch2,...> --manager-root <管理器目录> --confirm --json
	  hd2mod mod material set <Mod GUID或前缀> <patch1,patch2|none> --manager-root <管理器目录> --confirm --json
	  hd2mod mod create <逻辑 Mod 名称> --manager-root <管理器目录> --confirm --json
	  hd2mod mod rename <Mod GUID或唯一前缀> <新名称> --manager-root <管理器目录> --confirm --json
	  hd2mod mod notes set <Mod GUID或唯一前缀> <备注> --manager-root <管理器目录> --confirm --json
	  hd2mod mod notes clear <Mod GUID或唯一前缀> --manager-root <管理器目录> --confirm --json
	  hd2mod mod convert-to-option <Mod GUID或唯一前缀> --host <主体 GUID或唯一前缀> --manager-root <管理器目录> --confirm --json
	  hd2mod mod delete plan <Mod GUID或唯一前缀> [...] [--with-unshared-options] --manager-root <管理器目录> --output deletion-plan.json --json
	  hd2mod mod delete validate --plan deletion-plan.json --manager-root <管理器目录> --json
	  hd2mod mod delete apply --plan deletion-plan.json --manager-root <管理器目录> --confirm --json
	  hd2mod mod delete preview <Mod GUID或唯一前缀> [...] [--with-unshared-options] --library <Mod库目录> --json
	  hd2mod mod delete <Mod GUID或唯一前缀> [...] [--with-unshared-options] --manager-root <管理器目录> --confirm --json
	  hd2mod option show <Option GUID或唯一前缀> --library <Mod库目录> --json
	  hd2mod option enable <Option GUID或唯一前缀> --host <主体 GUID或唯一前缀> --manager-root <管理器目录> --confirm --json
	  hd2mod option disable <Option GUID或唯一前缀> --host <主体 GUID或唯一前缀> --manager-root <管理器目录> --confirm --json
	  hd2mod option enable-all <Option GUID或唯一前缀> --manager-root <管理器目录> --confirm --json
	  hd2mod option disable-all <Option GUID或唯一前缀> --manager-root <管理器目录> --confirm --json
	  hd2mod option move <Option GUID或唯一前缀> [...] --host <主体 GUID或唯一前缀> --position <插入槽位> --manager-root <管理器目录> --confirm --json
	  hd2mod option insert <Option GUID或唯一前缀> [...] --host <主体 GUID或唯一前缀> --position <插入槽位> --manager-root <管理器目录> --confirm --json
	  hd2mod option parent add <Mod GUID或唯一前缀> [...] --host <主体 GUID或唯一前缀> --manager-root <管理器目录> --confirm --json
	  hd2mod option parent remove <Option GUID或唯一前缀> [...] --host <主体 GUID或唯一前缀> --manager-root <管理器目录> --confirm --json
  hd2mod profile list --library <Mod库目录> --json
	  hd2mod profile show [名称或GUID前缀] --library <Mod库目录> --json
	  hd2mod profile create <名称> [--set-active] --manager-root <管理器目录> --confirm --json
	  hd2mod profile delete <名称或GUID前缀> --manager-root <管理器目录> --confirm --json
	  hd2mod profile rename <名称或GUID前缀> <新名称> --manager-root <管理器目录> --confirm --json
	  hd2mod profile set-active <名称或GUID前缀> --manager-root <管理器目录> --confirm --json
	  hd2mod profile clear-active --manager-root <管理器目录> --confirm --json
	  hd2mod profile add <配置> <Mod GUID或前缀> [...] --manager-root <管理器目录> --confirm --json
	  hd2mod profile remove <配置> <Mod GUID或前缀> [...] --manager-root <管理器目录> --confirm --json
	  hd2mod profile insert <配置> <Mod GUID或前缀> [...] --position <插入槽位> --manager-root <管理器目录> --confirm --json
	  hd2mod profile move <配置> <Mod GUID或前缀> [...] --position <插入槽位> --manager-root <管理器目录> --confirm --json
	  hd2mod profile reorder <配置> <按完整逻辑顺序的Mod GUID或前缀> [...] --manager-root <管理器目录> --confirm --json
	  hd2mod profile align export <配置名称、GUID或active> --library <Mod库目录> --output profile-spec.json --json
	  hd2mod profile align inspect profile-spec.json --manager-root <管理器目录> --json
	  hd2mod profile align plan profile-spec.json --manager-root <管理器目录> --output profile-align-plan.json --json
	  hd2mod profile align validate --plan profile-align-plan.json --manager-root <管理器目录> --json
	  hd2mod profile align apply --plan profile-align-plan.json --manager-root <管理器目录> --confirm --json
	  hd2mod deploy plan [配置名称、GUID或active] --manager-root <管理器目录> --game-data <游戏data目录> --output deployment-plan.json --json
	  hd2mod deploy validate --plan deployment-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod deploy apply --plan deployment-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --confirm --json
	  hd2mod deploy deactivate plan --manager-root <管理器目录> --game-data <游戏data目录> --output deactivation-plan.json --json
	  hd2mod deploy deactivate validate --plan deactivation-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod deploy deactivate apply --plan deactivation-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --confirm --json
	  hd2mod patch repackage inspect <Mod GUID或前缀> [...] --library <Mod库目录> --json
	  hd2mod patch repackage plan <Mod GUID或前缀> [...] --library <Mod库目录> --output repackage-plan.json --json
	  hd2mod patch repackage validate --plan repackage-plan.json --library <Mod库目录> --json
	  hd2mod patch repackage apply --plan repackage-plan.json --library <Mod库目录> --output <新的库外目录> --confirm --json
	  hd2mod equipment helmet-merge inspect <Mod GUID或前缀> [...] --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod equipment helmet-merge plan <Mod GUID或前缀> [...] --manager-root <管理器目录> --game-data <游戏data目录> --output helmet-merge-plan.json --json
	  hd2mod equipment helmet-merge validate --plan helmet-merge-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod equipment helmet-merge apply --plan helmet-merge-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --output <新的库外且游戏目录外目录> --confirm --json
	  hd2mod equipment armor-normalize inspect <Mod GUID或前缀> --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod equipment armor-normalize plan <Mod GUID或前缀> --manager-root <管理器目录> --game-data <游戏data目录> --output armor-normalize-plan.json --json
	  hd2mod equipment armor-normalize validate --plan armor-normalize-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod equipment armor-normalize apply --plan armor-normalize-plan.json --manager-root <管理器目录> --library <Mod库目录> --game-data <游戏data目录> --output <新目录> --confirm --json
	  hd2mod equipment cross-armor inspect <来源 Mod GUID或前缀> --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod equipment cross-armor plan <来源 Mod GUID或前缀> --manager-root <管理器目录> --game-data <游戏data目录> --output cross-armor-plan.json --json
	  hd2mod equipment cross-armor validate --plan cross-armor-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod equipment cross-armor apply --plan cross-armor-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --output <新的库外且游戏目录外目录> --confirm --json
	  hd2mod host-derived inspect <主体 GUID或前缀> [...] --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod host-derived plan decoration enable|disable <装饰 GUID或前缀> [...] --host <主体 GUID或前缀> --manager-root <管理器目录> --game-data <游戏data目录> --output host-derived-plan.json --json
	  hd2mod host-derived plan decoration enable-all|disable-all <装饰 GUID或前缀> [...] --manager-root <管理器目录> --game-data <游戏data目录> --output host-derived-plan.json --json
	  hd2mod host-derived plan helmet enable|disable <主体 GUID或前缀> [...] --manager-root <管理器目录> --game-data <游戏data目录> --output host-derived-plan.json --json
	  hd2mod host-derived plan rebuild <主体 GUID或前缀> [...] --manager-root <管理器目录> --game-data <游戏data目录> --output host-derived-plan.json --json
	  hd2mod host-derived validate --plan host-derived-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod host-derived apply --plan host-derived-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --confirm --json
	  hd2mod patch repair batch inspect [Mod GUID或前缀] [...] --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod patch repair batch plan [Mod GUID或前缀] [...] --manager-root <管理器目录> --game-data <游戏data目录> --output batch-repair-plan.json --json
	  hd2mod patch repair batch validate --plan batch-repair-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod patch repair batch apply --plan batch-repair-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --confirm --json
	  hd2mod patch repair inspect <Mod GUID或前缀> [base.patch_N] --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod patch repair plan <Mod GUID或前缀> <base.patch_N> --manager-root <管理器目录> --game-data <游戏data目录> --output same-key-plan.json --json
	  hd2mod patch repair validate --plan same-key-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --json
	  hd2mod patch repair apply --plan same-key-plan.json --manager-root <管理器目录> --game-data <游戏data目录> --output <新的库外目录> --confirm --json

Patch 底座原语（文件进、文件出；作用于任意 Patch 路径，不要求已登记进库，不取库租约，只写新目录）：
	  hd2mod patch entries list <patch_0 路径> --json
	  hd2mod patch entry show <patch_0 路径> <0xtypeid> <0xfileid> --json
	  hd2mod patch entry export <patch_0 路径> <0xtypeid> <0xfileid> --output <新目录> [--overwrite] --json
	  hd2mod patch compose --header <头部模板 patch_0> --pick <来源patch_0> <0xtypeid> <0xfileid> [--pick ...] --output <新目录> [--overwrite] --json
	  hd2mod patch edit <patch_0 路径> (--keys <要隐藏的unit> | --remove-key <key> | --add-key <key>) --output <新目录> [--overwrite] --json
	  hd2mod patch hide-unit <patch_0 路径> --keys <@keys.json 或 0xtypeid:0xfileid,...> --output <新目录> [--overwrite] --json

装备权威表（只读；直接读游戏 generated_customization_armor_sets）：
	  hd2mod gamedata equipment list --game-data <游戏data目录> [--kind cape|armor|helmet|all] [--archive-id <归档ID>] --json
	  hd2mod gamedata equipment show --game-data <游戏data目录> [--kind cape|armor|helmet|all] [--archive-id <归档ID>] --json

Unit 数据视图（只读；直接解析 Patch 内的 Unit 网格与骨骼，不要求已登记进库）：
	  hd2mod unit show <patch_0 路径> --keys <@keys.json 或 0xtypeid:0xfileid,...> --json
	  hd2mod unit geometry <patch_0 路径> --keys <...> --json
	  hd2mod unit bones <patch_0 路径> --keys <...> --json

	  hd2mod import batch inspect <文件夹、压缩包或文件> [...] --json
	  hd2mod import batch plan <文件夹、压缩包或文件> [...] [--add-to-profile <名称|GUID|active>] --manager-root <管理器目录> --output batch-import-plan.json --json
	  hd2mod import batch validate --plan batch-import-plan.json --manager-root <管理器目录> --json
	  hd2mod import batch apply --plan batch-import-plan.json --manager-root <管理器目录> --confirm --json
	  hd2mod import inspect <文件夹、压缩包或文件> --json
	  hd2mod import plan <文件夹、压缩包或文件> [--add-to-profile <名称|GUID|active>] --output import-plan.json
	  hd2mod import validate --plan import-plan.json --manager-root <管理器目录> --json
	  hd2mod import apply --plan import-plan.json --manager-root <管理器目录> --confirm --json
	  hd2mod context export --library <Mod库目录> --output context.json
	  hd2mod source inspect <VPK文件> [<模型名片段>] [--output source-model-report.json] [--overwrite] --json
	  hd2mod source retarget <VPK文件> [<模型名片段>] --avatar-toc <avatar Unit TocData> [--bone-hash <hash→名字表>] --output <输出目录> [--overwrite] --json
	  hd2mod vpk presets <VPK文件> [<VPK文件> ...] --json
	    只读诊断：列出每个模型有几套**材质预设**（mdl 的 skin family 表 = m_nSkin），
	    每套换了哪些槽位、来源材质在不在这次给的包里。**不产物、不改文件。**
	    L4N 生态里作者会把多套配色打进**同一个材质 VPK**，靠这张表切换；
	    这个命令就是用来确认"这个包到底有几套、缺哪几个"的。
	    要连材质包一起指过来，才核对得了来源是否存在。
	  hd2mod vpk rekey <Mod GUID 或前缀> [--archive-id <护甲归档>[,<头盔归档>]] [--disabled <unit:1,2;…>] [--head-merge on|off] --manager-root <管理器目录> --library <Mod库目录> --game-data <游戏data目录> --json
	    把 vpk2patch 产出的 Unit 换到某件护甲自己的 Unit 键上，其余件用隐藏 Unit 顶掉；产物写进 Overwrite/（来源不动）。
	    --head-merge off（默认）
	                    老做法：头由头盔套件承载，玩家必须把配套头盔 item 也穿上才有头。
	    --head-merge on
	                    **⚠️ 实验 / 不安全功能，必须同时带 --head-merge-consent，否则直接拒绝。**
	                    调用方（尤其是 agent）要先把风险讲清楚、拿到用户明确同意，再带这个标记。
	                    **头身合并**：头落到护甲套件胸部槽位的最外层、身体落到次外层，头盔套件一件都不写
	                    （于是游戏里那件头盔 item 没有模型，头由护甲自己带着）。
	                    层号不是写死的，按目标这件护甲胸部槽位实际有几层算；只有一层时装不下两件几何，
	                    自动退回老做法并在 warnings 里说明。
	                    **不安全点**：它把合并烘进生效层，之后每次换甲/编译都以它为输入；
	                    使用前必须明确告知用户「这是实验功能、可能让 Mod 与本工具的正常产物不一致」。
	    --disabled <unit:1,2;unit:3>
	                    要烘成关闭状态的 section（**来源** Unit 键空间，与 wardrobe.json 存的一致）。
	  hd2mod vpk2patch <VPK文件> [<VPK文件> ...] --output <输出根目录> [--avatar-toc <avatar Unit TocData>] [--game-data <游戏data目录>] [--material-source <分号分隔的 VPK 或目录>] [--components merge|all|none|<名字,名字>] [--json]
	    把**一批** VPK 逐个翻译成 patch：每个 VPK 出**一个** patch，只含它自己的资源。
	    自动识别类型：含 .mdl → 出 unit patch（零材质零贴图）；只有 .vmt/.vtf → 出材质/贴图 patch。
	    整批构成**解析集合**：材质 VPK 从队列里找模型（算 matcap 平均色要几何），
	    模型 VPK 从队列里找材质（Unit 必须引用正确的材质 id）。谁也不替谁多带东西。
	    产出在 <输出根目录>/<VPK 名>/ 下，文件名形如 9ba626afa44a3aa3.patch_0。
	    --head-merge on|off
	                    **⚠️ 实验 / 不安全功能，默认 off；传 on 必须同时带 --head-merge-consent。**
	                    调用方（尤其是 agent）要先把风险讲清楚、拿到用户明确同意，再带这个标记。
	                    on 会把「头身合并」**直接烘进 sectional 产物**（头的注册件从 slot0/layer0 挪到胸部层并留
	                    movedFrom），那份 patch 就不再是标准 7 槽位素体——属于协议外产物，后续一切都会以它为源。
	                    常规流程里这个条件应当在**编译阶段**（sectional → Overwrite）生效，不在转换阶段。
	    --matcap bake|albedo|metal   matcap 怎么处理（默认 bake；管理器导入传 metal）
	        bake    把 matcap 的面积加权平均色烘进底色（M3 实机验证过的做法）。
	                代价：matcap 的内容在**转换时**就固定了，"只换 matcap"的包（C1/C2 那种）
	                没法成为独立 patch——换 patch 换不掉颜色。
	        albedo  直接拿 matcap 当底色（贴图 id = hash(matcap 名)）。于是它由哪个 VPK
	                提供就归哪个 patch，C1/C2 成了真正可换的 patch。观感需要实机对照。
	        metal   丢掉 matcap 的亮度图案、只保留色相，整片抬到金属 F0（默认 0.96）。
	                依据：matcap 是加法高光图，当底色用时实测 F0 只有 0.14，于是"又黑又没反光"；
	                四档实机对照里这一档最像金属。**管理器导入走这一档。**
	    --id-namespace <来源标识> | --id-namespace-token <token>
	                   材质/贴图 id 的命名空间。**一批必须共用同一个值**：
	                   模型 patch 引用的材质 id 要与材质 patch 写出的相等。
	                   不传 = id 只由名字决定，会和库里其它没给命名空间的导入撞在一起
	                   （转换器会在报告与 stderr 上明确警告）。
	                   token 形如 vpk-060d479e4bc677d0，用于"只重转一批里的某一个包"。
	    --reuse-model <旧产物的 custom-model.json>
	                   沿用那份记下的素体 key 与 unit id 基。重构建（管理器里的「重构建」按钮）
	                   靠它把 unit id 接上——否则 id 重新随机，已登记的映射与件表全部失效。
	    --cutout a|b|rgb-inv|alpha|alpha-inv
	                   镂空材质的落地方式（见 CutoutStrategy）。默认 a = 历史行为。
	    --normal-flip-y on|off
	                   源法线图的 Y（绿）通道要不要翻。默认 off = 照源侧原样（DirectX）。
	                   NekoToon / pbr.vmt 用的就是 DirectX 格式（MareTF 的 --invert-green 用于把
	                   OpenGL 法线转过来），而 HD2 的法线约定没有文档：翻错的表现是
	                   "凸的地方看起来是凹的"，只能在实机上对比，所以留成开关。
	                   法线图不在来源里时会退回平面法线，并在报告里点名数量。
	    **这是管理器导入流程该走的路径。** 下面是 `source convert`（旧路径）的说明。
	  hd2mod source convert <VPK文件> [<模型名片段>] --avatar-toc <avatar Unit TocData> --game-data <游戏data目录> --output <输出目录> [--components merge|all|none|<名字,名字>] [--overwrite] --json
	    ⚠️ 旧路径：模型专用，把用到的材质**全部合并**进一个材质包（patch_1）。保留它只为 M1/M2 对拍。
	    把 VPK 切成 7 大身体部位 + 每个可切换 bodygroup 一个额外 Unit，各写成一个新 Unit 的 Patch。
	    外壳 Unit 从游戏本体护甲里按部位发现；带的是原版护甲的材质，所以形状对、贴图是原版护甲的。
	  hd2mod source convert 追加说明：
	    --components <merge|all|none|名字,名字>   配件怎么处理
	        merge（默认）  并进它主导部位的那份本体，仍然出七份 Unit，但模型完整。
	                      在"几十个 Unit 能不能被游戏正确注册/开关"验证通过之前用这个：
	                      先把材质验干净，否则材质的问题会被 Unit 的问题遮住。
	        none           丢掉配件，只出七份本体（模型会缺件，只适合排查"本体本身"）。
	        all            每个配件各成一份 Unit（37 份），给管理器逐个开关用。
	        名字,名字       只把列出的配件各成一份，其余丢掉。
	    --material-source <分号分隔的 VPK 或目录>
	        材质来源。给了它，每个 Unit 的每一段都指向**自己新造的**材质，
	        Material + Texture 会写进**独立的材质包**（同存档的下一个 patch 序号，
	        例如 9ba626afa44a3aa3.patch_1），与 Unit patch 同目录，管理器会把两者当作同一个 mod。
	        不给就只能沿用外壳护甲的材质——形状对、贴图是原版护甲的。
	        典型用法：--material-source "<L4D2根目录>;<L4D2根目录>\addons"
	        （模型的材质常由人物 addon 自带，只给游戏 pak01 会一个都找不到）。
	    --albedo-factor <(0,4] 的数>
	        底色压暗倍数（例如 0.4）。**默认不压。**
	        L4D2 的 NekoToon 会把 albedo 乘上一个 ≤0.30 的 lightwarp，HD2 的 PBR 没有这层上限，
	        所以直接搬过来会整体发白、皮肤尤其明显。压暗是最直接的补偿。
	        它改的是**观感**而不是正确性，没有实机对照就别定值——所以默认关闭。
	        只压底色，不碰法线/金属/粗糙；小图（<64px 的占位图）会跳过。
	  hd2mod agent skills list --json
	  hd2mod agent skills export [能力名称] --output <Skill父目录>
	  hd2mod agent skill export <能力名称> --output SKILL.md
	  hd2mod agent skill --output SKILL.md

全局参数：
	  --manager-root <目录>   包含管理器 settings.json 的目录。
	  --library <目录>        显式指定 Mod 库；优先级高于 settings.json。
	  --game-data <目录>      GameData 覆盖路径；部署命令要求真实游戏的 data 目录。
	  --registry-root <目录>  护甲注册协议目录；默认位于 LocalAppData 的 CowboyBingus/Helldivers2/ArmorRegistry。
	  --json                  输出机器可读 JSON。
	  --output <文件或目录>   import/deploy/patch plan、Patch 输出、context export、Agent Skill 导出使用。
	  --plan <文件>           import/deploy/patch validate 与 apply 所需的计划。
	  --overwrite             显式允许覆盖已有导出文件或已命名 Skill 目录中的 SKILL.md。
	  --host <GUID或前缀>      Option 操作的明确主体，或 decoration package plan 的明确目标主体。
	  --add-to-profile <目标>   import plan / import batch plan 专用；将目标配置身份与版本固定到导入计划，apply 只加入可部署条目，不自动部署。
	  --position <正整数>      Option 直属顺序或 Profile 逻辑顺序的从 1 开始插入槽位；末尾规则由对应命令的输出说明。
	  --limit <1-500>          gamedata 分页查询的单页条目数。
	  --cursor <cursor>        gamedata 返回的下一页游标；索引或覆盖图变化后会拒绝混用。
	  --with-effective         archive show 额外读取当前 Data-Patch 实际赢家。
	  --only-competition       override list 仅返回有竞争的 AssetKey 覆盖链。
	  --set-active              创建配置时同时将它设为活动配置。
	  --with-unshared-options   删除主体时同时删除没有幸存主体的递归 Option（仅 delete 命令可用）。
	  --confirm               所有写入命令的明确确认。

	安全边界：Mod 库写入要求桌面端关闭、严格库读取、跨进程库租约和显式 --confirm。mod delete plan 会冻结库状态、激活状态与待删目录内容，validate/apply 会重新确认。library sync 只更新 library.json 的节点记录，不会导入、删除、移动或部署 Mod，也不会写 Profile、激活状态或派生缓存。import --add-to-profile 仅加入明确计划中的配置，不自动部署。deploy apply 额外要求游戏退出、真实 GameData、双租约与完整 Patch 归属证明；不会接管未知 Patch，也不会执行 Mod Lua。批量 Patch 修复只会替换计划中仍确认过时且被 selected 的 Mod：每个 Patch 家族会先备份，候选失败会恢复原文件，成功后才更新对应库指纹并回建当前活动的管理器 Overwrite。主体派生 Overwrite 永不覆盖非管理器生成的 Overwrite。Patch 资源重打包、头盔合并、装饰外部包和单 Patch Same-key 修复都只写入新的库外目录；不会替换、自动导入、启用或部署结果。
""";
}



