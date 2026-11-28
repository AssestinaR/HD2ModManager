# vpk2patch 材质链分析：把材质输出到独立 patch（2026-11-28）

> 起因（用户原话）：**「L4N 平台允许游戏内切换材质，这导致一些材质包并非是独立 VPK，而是一个文件里包含多种材质；看起来我们得支持把材质输出到独立的 patch。」**
>
> 本轮只做**分析与提问**，不动代码。所有结论都标了可核对的 `文件:行`。

---

## 0. 结论先行（三句话）

1. **下游不缺能力。** 「一个材质变体 = 一个 patch = 一个可勾选/可排序的材质选项」这套东西**已经完整存在**（`patches.json` + `MaterialOptionSettings` + `OverwriteMaterializer` + `ApplyPlanner` 的部署顺序），现成样本就是 MourningVeil 的 B1/B2/B3 三个材质包。
2. **断点只有一处，但它有四层皮：** 「一个 VPK → 一个材质 patch」这条约定从**索引**一路钉到**报告字段**，每一层都有一个"单值"或"按 basename 去重"的决定，任何一层不改都拆不开。
3. **三种"一个文件装多种材质"的写法，今天的损失程度完全不同**（见 §3.6）：一种只是白写进包里用不上，一种会**静默只剩第一份**，还有一种会**整个材质合成失败**。所以"先确定你要支持哪一种"不是细节问题，它决定要不要改索引层。

---

## 1. 材质从 VPK 走到上机：七道关

| # | 层 | 代码 | 这一层决定什么 |
|---|---|---|---|
| ① | 归档索引 | [`SourceMaterialSource`](../../HD2SourceMigration/VpkConversion/SourceMaterialSource.cs) | 材质/贴图**按裸名**能不能找到；`ScopedTo()` = 自身优先、整批兜底 |
| ② | 规划 | [`VpkImportPlanner`](../../HD2SourceMigration/VpkConversion/VpkImportPlanner.cs) | 谁是谁的材质包（按材质**目录**求交集）；组件开关包在这里被剔出去 |
| ③ | VMT 解析 | [`VmtDocument`](../../HD2SourceMigration/VpkConversion/VmtDocument.cs) | 键值展开（含 `patch`/`include`）；**子块默认丢弃** |
| ④ | 身份 | [`Hd2AssetId`](../../HD2SourceMigration/VpkConversion/Hd2AssetId.cs)、[`SourceMaterialConverter.BuildMaterialIdentity`](../../HD2SourceMigration/VpkConversion/SourceMaterialConverter.cs) | 材质 id |
| ⑤ | 合成 | [`SourceMaterialConverter.Convert`](../../HD2SourceMigration/VpkConversion/SourceMaterialConverter.cs) | 一个材质名 → 一个 HD2 材质 + N 张贴图 |
| ⑥ | 装配 | [`VpkPatchAssembler`](../../HD2SourceMigration/VpkConversion/VpkPatchAssembler.cs) | 一个 **materialSession** → 一个 patch 文件 |
| ⑦ | 收口/部署 | [`VpkPayloadCollector`](../../HD2ModCore/Infrastructure/VpkPayloadCollector.cs) → `patches.json` → `MaterialOptionSettings` → [`OverwriteMaterializer`](../../HD2ModCore/Infrastructure/OverwriteMaterializer.cs) → `ApplyPlanner` | 哪个 patch 是 unit、哪几个是材质选项、谁覆盖谁 |

---

## 2. 已经成立的事实：材质"可切换"的物理基础在 ④ 就埋好了

`BuildMaterialIdentity` 的**根是材质名**，不是 `$basetexture`：

- `SourceMaterialConverter.cs:3255-3273` —— 注释写得很清楚：Lilium_Sancta 的白/粉/黑三款里**同一个材质名**指向不同底色与不同 matcap，**必须**算成同一个 id，否则"换另一个颜色包时 section 找不到材质，游戏里就是品红"。
- `BuildMaterialIdentity`（`SourceMaterialConverter.cs:3365-3381`）只接受 `baseTexture`（此处实际传的是 stem）/`|emission`/`|alphaclip`/`|matcap:`/`|matcaptint:`。

于是：**同名材质 → 同 id → 多个 patch 都提供它 → 部署顺序决定谁生效。** 这条链今天就是完整的：

- `OverwriteMaterializer.ResolveMaterialLayers`（`:210-240`）取"启用的材质层"，默认全启用，注释明说"全部启用最多是高序号覆盖低序号里同 id 的内容"。
- `OverwriteMaterializer.AllMaterialPatches`（`:167-177`）：**顺序沿用 `patches.json` 的编号，序号大的后部署，覆盖同 id 的内容。**
- `ApplyPlanner`（`:111-124` 分组、`:161-191` 连续编号）用 `DeployOrder` 而不是源序号，注释："用户在材质列表里排序就是这个目的——决定多个材质同时启用时谁覆盖谁。"
- `SectionalPatchGroupEntry.Order/OptionName/Notes/ImageFileName`（`SectionalPatchManifest.cs:70-90`）：**"每个材质选项恰好对应一个 patch"**。

现成样本：`E:\mod\MourningVeil基础材质B1/B2/B3*.vpk` 三个包、同一个模型、同名的材质、不同的底色 —— 这正是"材质选项"。Milltina 的 `头发-白/黑/灰/紫`、`衣服-白黑/黑金/黑银` 同理。

> **所以真正的差别只有一句：今天"一个变体"必须等于"一个 VPK"。**

---

## 3. 缺口清单（按层）

### 3.1 VMT 层：`$texturegroup` 解析完就丢

- `VmtDocument` 的设计就是**扁平**的（`:14-17`："只保留顶层键值……`Proxies` 之类的子块仍然跳过"）；`Block.Children` 只有 `patch` 材质的 `insert`/`replace` 会被读（`:287-297`）。
- Source 的材质预设写法是 `"$texturegroup" "skinfamilies" { "0" { ... } "1" { ... } }`。实测按现在的 `ParseBlock`（`:336-342` 的容错 `{` 分支），它会变成：
  - `Values["$texturegroup"] = "skinfamilies"`
  - `Children["0"] / Children["1"] …`（每个子块里有自己的 `$basetexture` 等覆盖）
  - **即数据其实读得出来，只是没有消费者。**
- 另一种常见嵌套 `"$texturegroup" { "skinfamilies" { ... } }` 会落到 `Children["$texturegroup"].Children["skinfamilies"]`。**两种形状都要认**，否则一半包读不到。

### 3.2 索引层：同名不同目录的 VMT 只留一个（比"不拆 patch"更早的一道坎）

- `SourceMaterialSource.Index`（`:140-166`）与 `ScopedTo`（`:192-213`）都用 `entry.FileName` 当字典键（`:153`、`:156`、`:200`、`:205`）。
- 后果：`materials/variants/red/body.vmt` 与 `materials/variants/blue/body.vmt` **在进入转换之前就已经只剩一份**（先到先得）。
- 这条今天对普通包是"已知隐患"（材质 id 用 basename 的同一个病根，见 `Hd2AssetId.cs:18-27`），但对"按目录表达变体"的包是**直接丢数据**。

### 3.3 转换器层：一个材质名只能产出一个材质

- `Convert(string materialName)`（`SourceMaterialConverter.cs:1998`）→ `MaterialSynthesisResult`（**一个** `SynthesizedMaterial`）。
- 身份串没有"变体"这个维度（`BuildMaterialIdentity` 的五个入参里没有）。
- 要产多变体，需要"一个源材质 → N 个 (id, 产物)"，而 **id 相同还是不同**是个必须先定的设计问题（见 §4.2）。

### 3.4 装配层：只有一个 `materialSession`

- `VpkPatchAssembler.cs:509` `var materialSession = new CanonicalPatchSession();`；材质与贴图全部 `AddEntry` 到它（`:1109-1115`、`:1470-1476`）。
- 写出时只有一个 `packName`（`:809-819`），文件名由调用方给：CLI 固定 `materialPackFileName: $"{ArmorArchiveHex}.patch_0"`（`CliApplication.cs:3990`）。
- `addedMaterialIds` 去重（`:1104`）意味着**同一个 session 里同 id 的第二个变体必然被静默丢弃**——这不是"要不要拆"的问题，是"不拆就必然只有一个"。

### 3.5 结果与报告层：全是单值

| 位置 | 字段 |
|---|---|
| `VpkPatchAssembler.cs:239` | `VpkPackageResult.MaterialPackPath` |
| `VpkConversionReport.cs:71` | `VpkConversionPatchSummary.MaterialPatch` |
| `CliApplication.cs:4623` | JSON `materialPatch` |
| `CliApplication.cs:4746-4748` | 人读输出的"→ 目录/patch" |

### 3.6 收口与清单层

- `VpkPayloadCollector.cs:125-131` 只从 `patch.MaterialPatch` 一个字段找材质 patch；找不到就落到 §② 的兜底（模型目录的 `patch_0` 当 unit，其余按序号排）。
- `SectionalPatchManifestFile.Match`（`:349-359`）按**单值**匹配 `unitPatch`/`materialPatch`；多出来的 patch 会走 `:128` 的兜底 `patchIndex == 0 ? Unit : Material` —— **角色对，但没有来源、也没有名字**。
- `DefaultOptionName`（`:335-347`）用 **VPK 名**做选项名 ⇒ 同一 VPK 拆出的 N 个变体在界面上全叫同一个名字。

### 3.7 模型侧：`numskinfamilies` 三个 int 被跳过（本可以当权威判据）

`SourceModelReader.cs:51-53`：从 `CdTextureOffsetOffset = 216` 直接跳到 `BodyPartCountOffset = 232`。
而 studiohdr_t 里 220/224/228 正是 `numskinref` / **`numskinfamilies`** / `skinindex`。
也就是说：**模型自己就写着"我有几套材质预设"，我们从来没读。** 判"这个包是不是多材质"时它是唯一权威，比猜目录名可靠。

### 3.8 四种写法今天的实际损失（这条决定了工作量的量级）

| 写法 | 今天会怎样 | 损失 |
|---|---|---|
| **(a)** `$texturegroup "skinfamilies"` | 只有顶层 `$basetexture` 生效；若族里没有顶层底色 ⇒ **整个材质合成失败**（兜底灰 / 缺失） | 真丢，且表现像"材质坏了" |
| **(b)** 同名不同目录（`variants/red/body.vmt`） | 索引阶段只剩第一份（§3.2） | 真丢，**且无任何报告** |
| **(c)** 不同文件名（`body_red.vmt` / `body_blue.vmt`） | 全部转成不同 id、全部进**同一个** patch；模型只引用其中一个 | 不丢，但另外几个是死重量，无法切换 |
| **(d)** **mdl skin family 表选材**（实物样本用的就是这个） | 同 (c)：全部进同一个 patch，但**只有族 0（origin）被 Unit 引用** | 不丢，但另外 3 套**选不到** —— 这就是"缺材质" |

> 我扫了本机库（63 个 VPK / 881 个 VMT）：**`$texturegroup` / `$skin` 命中 0 个**（脚本 `.local-notes/probe/vpk_skin_scan.py`）。
> 再扫 Downloads 里那三个实物包（27 个 VPK / 125 个 VMT）也是 **0 命中** —— 因为 (d) 的信息**不在 VMT 里，在 mdl 头里**
> （`numskinfamilies` / `skinindex`）。这一点很关键：只搜 VMT 会得出"没有多材质"的错误结论。
> (a) 的文档依据见 `docs/agent/vpk-to-hd2-conversion-plan.md:1908`（*L4N 的"材质预设"是 `$TextureGroup "skinfamilies"`*）。

---

## 4. 三个问题现在都有答案了（2026-11-28 实物样本已定）

### 4.1 变体在包里怎么表达 → **mdl 的 skin family 表**

实物样本（Downloads 里三个 L4D2 包）证明：模型 VPK **一个 VMT 都没有**，材质包按预设分目录存放
（`materials/emmalimbover/{origin,white,blue,orange}/…`），而 **mdl 头里写着 `numskinfamilies = 4`**，
`skinindex` 表把每个槽位映射到本预设的材质名。族 0 = 恒等（origin），族 1..3 指向前 17 个槽的另一套材质。

- 复核方式：`.local-notes/probe/mdl_skins.py`（打印材质名表 + 逐族槽位映射）、`vpk_list.py`（列条目/看 VMT 正文）。
- 因此 §3.1 的 `$texturegroup` 是**同一机制的 QC 写法**（编译进 mdl 后就成了这张表），不必单独支持；
  §3.2/§3.6 的两种"按目录/文件名"写法在这批样本里并不存在。
- ⚠️ 语义单位是 **skin 序号，不是单个材质**：选了预设 2，**所有**槽位一起换成各自的预设 2。

### 4.2 变体之间"同 id" → **是，而且这是唯一可行的**

材质 id 的根是材质名（§2），所以预设 f 的 patch 只要**沿用槽位的材质名**、换成 family f 的内容，id 自然不变 ⇒
Unit 不用改、运行时不用改、靠部署顺序覆盖。

### 4.3 "切换"发生在哪一层 → **部署前选择**，且已完整实现

用户裁定：「我们已经有了完整实现，只是没有把 VPK 里的所有材质选项拿出来」。所以运行时（`set_resource_override`）
这一层**不需要动**，也不需要验证 `'material'` 类型。

👉 实施计划见 [`vpk2patch-material-presets-plan-20261128.md`](vpk2patch-material-presets-plan-20261128.md)。

---

## 5. 风险

1. **§3.2 与 §3.4 是两个独立的重构点**，任一做出都会表现为"材质少了一半"，而今天这两处**都没有报告**。建议：先补一份"变体清单"（只读、进转换报告），再动产物。
2. **兼容性**：`vpk2patch.json` 的 `materialPatch` 与 `patches.json` 的 `sourceName/optionName` 都是单值；改成列表后必须能读旧值（旧库里有真实用户数据）。
3. **重构建可复现**：`mod rebuild` 会重跑转换。变体的**顺序与命名**必须确定性（报告顺序 = patch 序号 = 选项顺序），否则每次重构建都会重排选项、把用户设的 Order/名字接错行（`SectionalPatchManifestFile.cs:130-148` 那条"按来源认领用户字段"的逻辑会直接踩中）。
4. **不新增环境变量开关**（沿用上次的口径：过度防御不可取）。要不要拆应当由**包里的客观结构**决定，不由开关决定。

---

## 6. 建议的最小落地顺序（供你选，不是现在就做）

0. **只读诊断**：`hd2mod vpk materials <vpk>` —— 列出"每个材质名 → 变体数 / 变体来源 / 是否 skinfamily"，不动任何产物。先让"这个包到底有几套材质"变成看得见的东西。
1. **索引层**：`SourceMaterialSource` 支持同名多份（键从 `FileName` 扩到 `entryPath`，`OwnedVmtNames` 保持不变以免炸现有调用）。
2. **解析层**：`VmtDocument` 暴露 skinfamily 变体（两种嵌套形状）+ `SourceModelReader` 读 `numskinfamilies`。
3. **转换层**：一个源材质 → 多变体产物（同 id）。
4. **装配层**：一变体一 session / 一 patch；报告字段从单值改列表（读旧值要退化）。
5. **清单层**：选项名带变体名；`SectionalPatchManifestFile` 的"按来源认领"要能区分同源多变体。

---

## 7. 附：我这一轮查过、可以省下重复劳动的事实

- `VmtDocument` 的 `Children` 是**解析出来了但没有消费者**（只有 `insert`/`replace`），所以 skinfamily 不需要重写分词器。
- `SourceMaterialSource` 的 `TryReadVmt/TryReadVtf` 是**每次重新打开 VPK**（`:355-368`），所以"支持同名多份"不会引入常驻内存问题。
- `VpkPayloadCollector` 的编号规则（unit=0、材质 1..N）**已经与"来源 VPK"解耦**，它只看报告给的顺序 —— 一个 VPK 给多个材质 patch 在它这一层是天然支持的，只要报告能给出列表。
- 报告里 `patches[]` 是"每个 patch **组**一条"（`VpkConversionReport.cs:107-116` 的注释就是"每个 patch 对应一个来源 VPK"），改成"每个来源一条、条内带多个材质 patch"比改成"每个 patch 一条"更小、也不破坏 `FindPatch` 的语义。
