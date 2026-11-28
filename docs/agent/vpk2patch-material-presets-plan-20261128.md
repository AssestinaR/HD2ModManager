# 材质预设（skin family）拆成独立 patch —— 实施计划（2026-11-28）

> 承接 [`vpk2patch-material-multi-variant-analysis-20261128.md`](vpk2patch-material-multi-variant-analysis-20261128.md)。
> 那一轮的问题是「变体在包里怎么表达」，现在有实物答案了：**mdl 的 skin family 表**。
>
> 用户对切换机制的裁定（原话）：**「我们已经有了完整实现，只是没有将 vpk 中的所有材质选项给拿出来，也就是说现在只是缺材质，不缺别的任何东西。」**
> 所以本计划**不动运行时、不动 Unit、不动部署顺序语义**，只做「把包里那几套材质变成几个可勾选的材质选项」。

---

## 1. 实物证据（可复现）

样本：`C:\Users\Administrator\Downloads` 下三个 L4D2 包（橘雪莉 / 二阶堂希罗 / 樱羽艾玛，魔法少女的魔女裁判主题）。
每个包 = **8 个模型 VPK**（对应 8 个生还者）+ **1 个「材质」VPK**。

| 事实 | 怎么验的 |
|---|---|
| 模型 VPK 里**一个 VMT/VTF 都没有**（只有 mdl/vvd/vtx/vgui/addoninfo） | `python .local-notes/probe/vpk_list.py <vpk>`，10 条目 |
| mdl 头：`numtextures == numskinref`，**`numskinfamilies = 4`**（三个包都是 4 族） | `python .local-notes/probe/mdl_skins.py <vpk> models/survivors/survivor_namvet` |
| 材质名表 = 4 套预设的**并集**；family 0 = 恒等（origin），family 1..3 把前 17 个槽指向本预设的材质 | 同上，逐族打印 |
| 材质包按预设**分目录**：`materials/emmalimbover/{origin,white,blue,orange}/*.vmt` | `vpk_list.py` 条目表 |
| 变体 VMT 就是普通 `VertexlitGeneric`，只有 `$basetexture`（与 `$bumpmap`/`$phongexponenttexture`）指向本预设 | `vpk_list.py --vmt` |

三份包的规模：

| 包 | numtextures/skinref | numskinfamilies | numbodyparts |
|---|---|---|---|
| 樱羽艾玛 for bill | 40 | **4** | 22 |
| 橘雪莉 for bill | 46 | **4** | 24 |
| 二阶堂希罗 for bill | 36 | **4** | 26 |

外部佐证：
- 本仓 [`docs/agent/external/L4D2-AUTHORITATIVE-FACTS.md:257`](external/L4D2-AUTHORITATIVE-FACTS.md#L257) —— **`numskinref` 恒等于 `numtextures`**（语料 3301/3301），所以「槽数 = 材质名数」是可靠前提。
- [`vpk-to-hd2-conversion-plan.md:1908`](../vpk-to-hd2-conversion-plan.md#L1908) —— L4N 的"材质预设"就是 `$TextureGroup "skinfamilies"`；L4N 读**模型的 skinfamily 表**生成菜单。
- [L4N 相关的作者说明](https://afdian.com/p/f264c436e46e11efbf9652540025c377) —— 菜单末尾有 **Skin** 选项（= `m_nSkin`）。
- [TLS 材质组科普](https://www.bilibili.com/opus/1032706040048648201) —— QC 里 `$texturegroup skinfamilies { { 材质A 材质B } { ... } }`，每个内层大括号就是**一族**（按槽位顺序列材质名），与本计划读到的 `skinindex` 表同构。

---

## 2. 今天发生了什么（按代码走一遍，就能看出"缺"在哪）

1. **模型 VPK 转换**（`ConvertVpkAsync` 的模型分支）
   `MaterialPaths` = mdl 里的 40 个名字；三角形的 `material` 是**槽位下标**，我们直接拿 `MaterialPaths[槽位]` 当材质名
   ⇒ 得到的是 **family 0（origin）** 那一套（因为三份包的 family 0 都是恒等）。
   `RequiredStems` = 几何真正用到的 17 个 ⇒ Unit 只引用这 17 个 id。
2. **材质 VPK 转换**（同一函数，`!isModel` 分支）
   `scope.OwnedVmtNames` = 包里的 40 个 VMT ⇒ **40 个材质全部写进同一个 patch**。
   其中 23 个（另外三套预设）没有任何 Unit 引用 → `VpkMaterialOutcome.SourceMaterialIndex = -1`（"本 VPK 自带、模型没用到"）。
3. **上机结果**：只有 origin 那一套能被看到；另外三套是**占体积但选不到**的死重量。

> 所以「缺材质」的准确含义是：**三套预设缺"成为选项"的身份**，它们的像素其实已经在包里了。

---

## 3. 目标形态

```
<archive>.patch_0     Unit（不变；仍引用 17 个槽位材质 id）
<archive>.patch_1     预设 0（origin）：17 个槽位材质 + 它们的贴图
<archive>.patch_2     预设 1：同样那 17 个**名字**，内容取自 family 1
<archive>.patch_3     预设 2
<archive>.patch_4     预设 3
```

支撑这条路的既有事实（都不需要改）：

| 事实 | 位置 |
|---|---|
| 材质 id 的**根是材质名**，不是 `$basetexture` | `SourceMaterialConverter.cs:3255-3281` |
| 多个 patch 提供同一个 id 时，**后部署的覆盖先部署的** | `OverwriteMaterializer.cs:167-177`（`AllMaterialPatches` 注释） |
| 材质层 = "启用集合"，默认全启用 | `OverwriteMaterializer.ResolveMaterialLayers`（`:210-240`） |
| 每个材质选项 = 一个 patch，可命名/备注/配图/排序 | `SectionalPatchManifest.cs:70-90`、`MaterialOptionSettings` |
| 部署时按 `DeployOrder` 连续编号，**与源序号无关** | `ApplyPlanner.cs:111-124`、`:161-191` |

⇒ **同一个名字在 4 个 patch 里各写一份内容 = 4 个可切换的预设。** 这就是「把 VPK 里的所有材质选项拿出来」。

---

## 4. 改动清单（按依赖顺序，每步可独立验证）

### P1 `HD2SourceModel`：读 skin family 表

- `SourceModelReader` 增三个常量：`SkinRefCountOffset = 220`、`SkinFamilyCountOffset = 224`、`SkinIndexOffset = 228`
  （现在是从 `216` 直接跳到 `232`，见 `SourceModelReader.cs:51-53`）。
- `SourceModelDocument` 增 `SkinFamilies`（`IReadOnlyList<SourceSkinFamily>`，每族一条按槽位排列的材质名）。
- 校验两条，**任一条不成立就不拆预设**（并记诊断，不抛）：
  1. `numskinref == numtextures`（外部语料 100% 成立）；
  2. `0 < numskinfamilies <= 上限`（取 64，够用且能挡住坏包）。
- 单测：用三份实物 mdl 当 fixture（或抽成精简 fixture）钉住：族数 4、family 0 恒等、family 1 的槽 0 → `ekufaceBlue`。

### P2 `SourceMaterialConverter`：允许"用 A 的内容造 B 的名字"

- `Convert(name)` → `Convert(name, string? identityName = null)`。
- 只有 `BuildMaterialIdentity` / `DeriveMaterialId` 用 `identityName`；**贴图名、模板、观感、matcap 全部照旧来自 `name`**。
- 为什么必须这样：贴图 id 由 basename 派生（`Hd2AssetId.Texture`），若连贴图名一起改，四个预设的贴图会互相覆盖。
- 单测：同一份 VMT 用两个身份名 → 材质 id 不同、贴图 id 完全相同。

### P3 预设规划（新文件 `MaterialPresetPlan`，放 `HD2SourceMigration/VpkConversion/`）

输入：模型文档（skin 表 + 材质名表）、模型几何（算"用到哪些槽"）、材质包的 VMT 名录。
输出：每族一条 `MaterialPreset(Name, Entries, Skipped)`，`Entries` = `(输出名, 来源名)`。

规则（每条都要有理由，写进代码注释）：

1. **只处理几何真正用到的槽**（`UsedMaterialIndices`）。否则 40 槽里那 23 个填充槽会被当成材质，每个预设白背 23 个材质。
2. `输出名 = names[table[0][s]]`，`来源名 = names[table[f][s]]`；两者相同也要写进本预设（**自洽**：用户只勾这一个预设时不依赖别人）。
3. 来源 VMT 不存在 ⇒ 该槽回落到 `输出名` 自己的 VMT，并逐条报"这一族缺 X，回落到 origin"。
4. 族数 = 1、或拿不到模型 ⇒ **不拆**（保持今天的行为），诊断里写明原因。
5. 预设名派生：取本族**与 family 0 不同的那些来源 VMT 的公共目录段**（实测 `emmalimbover/blue/` → `blue`；`white`/`orange` 同理）；取不到就用 `预设 N`。
6. 顺序 = mdl 里的族顺序（确定性；重构建可复现）。

### P4 装配器：一变体一 session

- `VpkPatchAssembler`：`materialSession`（`:509`）→ 会话列表；`ResolveAndEmitMaterials` 按预设分组写，`addedMaterialIds`/`addedTextureIds`/`textureSourcesById` 的语义改成**每会话一份**。
- `VpkPackageResult.MaterialPackPath` → `MaterialPackPaths`（`IReadOnlyList<string>`）。
- 文件名：预设 0 仍是 `{archive}.patch_0`（**与今天同名**，避免把老库的路径约定打散），其余 `{archive}.patch_1..N`。
- `materialPackFileName` 参数（`CliApplication.cs:3990`）改成"前缀"语义。

### P5 报告与清单（向后兼容是硬要求）

| 位置 | 改法 |
|---|---|
| `VpkConversionPatchSummary.MaterialPatch` | → `MaterialPatches`；**读旧 JSON 的 `materialPatch` 单值要能退化** |
| `CliApplication.ProjectConversion`（`:4623`） | 同时写 `materialPatch`（首个，兼容旧读方）与 `materialPatches`（列表） |
| `VpkPayloadCollector`（`:125-131`） | 按列表顺序展开，序号连续 |
| `SectionalPatchManifestFile.Match`（`:349-359`） | 支持列表；`DefaultOptionName`（`:335-347`）对同源多 patch 用**预设名** |
| `MaterialOptionSettings` | 不改（已有 Order/Name/Notes/Image） |

### P6 诊断命令（建议同批做，很小）

`hd2mod vpk presets <vpk> [<vpk>...] [--model <vpk>] --json`：
打印每个模型的族数、每族的槽位映射、来源是否存在、建议的预设名。**不产物**。
先让"这个包到底有几套材质、缺哪几个"变成看得见的东西，再谈产物。

---

## 5. 风险与对策

| 风险 | 对策 |
|---|---|
| 材质包单独转换（队列里没有模型） | 不拆，行为与今天一致；诊断说明"缺模型，无法拆预设" |
| 多模型批（8 个模型共用一个材质包） | 管理器按组转换（`VpkImportService` 每组一个临时目录 + 每组一次 `vpk2patch`，见 `VpkRebuildService.cs:224-226` 的 `sources`），所以每次只有一个模型；直接命令行整批时取"报告里该模型"的族表，拿不到就不拆 |
| `numskinref != numtextures` | 不拆 + 诊断（不做猜测性映射） |
| 同 id 多 patch 的覆盖语义 | 依赖既有契约（B1/B2/B3 已实证）；本计划只增加提供者，不改变"后部署赢" |
| 体积 | 从"1 个 40 材质"变成"4 个 17 材质"，共享贴图（lightwarp、部分法线）会重复 4 份。**先实测一份包的总大小**再定；超预期就先把共享贴图改成"只由预设 0 提供"，但这会破坏自洽，作为退路而非默认 |
| 旧库兼容 | 报告 `materialPatch` / 清单 `optionName` 都按"旧单值可读"实现，且写测试 |
| 重构建可复现 | 族顺序 = mdl 顺序；patch 序号 = 族序号；预设名派生是纯函数 |

---

## 6. 验收

1. 三份样本包导入 → 每个 Mod 的材质选项列表 = **4 行**，名字能区分（`origin`/`white`/`blue`/`orange` 或 `预设 N`）。
2. 只勾 origin、只勾 white、全勾 → 上机外观分别正确（全勾时按顺序，最后一个赢）。
3. 老库 Mod（MourningVeil B1/B2/B3 折并那种、单族模型）行为**逐字节不变**。
4. `dotnet build -c Debug` 0 警告 0 错误；`dotnet test -c Debug` 绿（含新增单测）。

---

## 7. 需要你确认的两处（其余我已按证据定了）

1. **选项名从哪来**：我建议用"包内目录名"（`white`/`blue`/`orange`），取不到才用 `预设 N`。
2. **预设 0 的选项名**：沿用既有的「模型内置材质」，还是用材质包的名字？

---

## 8. 进度（P1 + P6 已完成）

**做了什么**

- `SourceModelReader` 读 `numskinref`(220) / `numskinfamilies`(224) / `skinindex`(228)；
  表头自相矛盾、越界、族数离谱一律记诊断并把表交空（不猜）。
- `SourceModelDocument.SkinFamilies` / `SkinRefCount` / `HasMaterialPresets`
  （槽位数必须等于材质名数，否则不算可信的表）。
- `MaterialPresetPlan.Describe(model, usedSlots, sourcePathOf)`：族表 → 预设列表（纯计算，无 IO）。
- `hd2mod vpk presets <vpk...> [--json]`：只读诊断，打印族数、每族换掉的槽、来源材质在不在包里。
- 单测：`SourceSkinFamilyTests`（8 条，合成 mdl）+ `MaterialPresetPlanTests`（11 条）。

**实物复核**（`hd2mod vpk presets`，三份 L4D2 包 + 库里一个）

| 包 | 模型 | 材质名 | 族 | 每族换的槽 | 派生出的预设名 |
|---|---|---|---|---|---|
| 樱羽艾玛 for bill | survivor_namvet | 40 | 4 | 0 / 7 / 8 / 8 | `blue` / `orange` / `white` |
| 橘雪莉 for bill | survivor_namvet | 46 | 4 | 0 / 10 / 8 / 9 | `pink` / `green` / `dark` |
| 二阶堂希罗 for bill | survivor_namvet | 36 | 4 | 0 / 6 / 6 / 6 | `sakura` / `emerald` / `blue` |
| （臂模型）以上三个 | v_arms_bill | 33/39/26 | 4 | 同上量级 | 同上 |
| **恋星milfy**（既有库） | survivor_namvet | 29 | **10** | 0 / 5 / 5 / 2 / 2 / 1 / 1 / 1 / 1 / **0** | 全叫 `koihoshi`（同一目录，派生不出） |

**这张表暴露了一件计划里没想到的事**：既有库里就有多族模型（恋星milfy 10 族），
而且它的形状与 L4N 那三份**根本不同**：

- L4N 三份：每族换 7~10 个槽（占用到槽位的 45%~60%），是**完整的几套配色**。
- 恋星milfy：每族只换 1~5 个槽（3%~17%），还有一族**一个槽都没换** —— 那是 VRM 转换工具
  把"每个材质变体"各摊成一族的结果，**不是整套配色**。

⇒ 这直接影响 §5 里"体积"那条，也影响"一套预设 = 一个自洽 patch"这个默认形态：

| 形态 | L4N 三份（4 族，每族换一半） | 恋星milfy（10 族，每族换一两个） |
|---|---|---|
| **A. 自洽**（每族一个完整 patch） | 4 个 patch ≈ 与今天同样总大小 | **10 × 全部材质 ≈ 1.5 GB**（材质包本身 150 MB） |
| **B. 增量 + 必装基底**（基线 patch 装全部槽位、恒部署；变体 patch 只装它换掉的槽） | 1 + 3 个 patch，总大小 ≈ 今天 | 1 + 9 个 patch，每个几 MB |

B 需要在部署契约里加一层"必装材质基底"（与现在"unit 层恒装 + material 层可选"同构），
`SectionalPatchManifest` / `OverwriteMaterializer` / 选项表各加一处；A 什么都不用加。

**下一步等这一条定**（其余按计划继续）。

---

## 9. 形态已定：**增量 + 必装基底**（2026-11-28，按实物证据定）

不是拍脑袋选的 —— 源侧语义本来就是增量：

> `m_nSkin = f` 时，本族没动的槽**仍然用第 0 族那份材质**。实测樱羽艾玛 family 3（white）保留了
> origin 的 `TAC 3` 与表情图；橘雪莉 family 1（pink）保留了 `cloth1`。

所以「自洽的整套」不只是浪费，它还把源侧"没换"表达了两次。定案：

| | 形态 |
|---|---|
| 转换 | 一个预设一个 patch。**编号最小的那份是基底**（装几何用到的全部槽位），其余只装本族换掉的槽 |
| 命名 | 基底沿用调用方给的名字（材质 VPK → `patch_0`）；第 k 个 = 基底序号 + k |
| 贴图 | 按 id 全局去重：同一张图只进最早需要它的那个 patch（实测 4 个包之间贴图**零重叠**，基底 29 张、变体 8~9 张） |
| 清单 | `patches.json` 里同源多条时，编号最小那份标 `required: true`（`SectionalPatchGroupEntry.Required`） |
| 部署 | `OverwriteMaterializer.ResolveMaterialLayers` 把 `required` 的**恒装** —— 与 unit 层恒装同一个道理 |
| 界面 | `MaterialOptionView.Required` 供详情页禁止取消勾选；旧清单没有这个字段 ⇒ `false`，行为不变 |
| 预设名 | 派生自包内目录；**同一个名字出现在多个预设上时全部作废**（改用"预设 N"）——实测恋星milfy 9 个变体全在同一目录，派生出来全叫 `koihoshi`，那样的名字等于没有 |

**已实现并实测**（P2~P5）

- `Convert(name, identityName)`：用变体材质的内容造槽位名的材质（只换 id，贴图名不动）。
- `VpkPatchAssembler`：材质预设走独立 session；`MaterialPackPaths` 变成列表；
  `ShiftPatchIndex` 负责"基底序号 + k"。
- 报告新增 `materialPatches`（列表，旧 `materialPatch` 保留）+ `materialPresetNames`（一一对应的预设名）。
- `VpkConversionReport` / `VpkPayloadCollector` / `SectionalPatchManifestFile` 全部按列表处理；
  变体 patch 的统计数字留空（报告只给"这个来源一共多少"，照抄就是在骗人）。
- 单测：`SourceSkinFamilyTests`(8) + `MaterialPresetPlanTests`(11) + `MaterialPresetPatchesTests`(7)
  + `ConvertWithAnIdentityName…`(1)。

**端到端实测（樱羽艾玛 for bill + 它的材质包）**

```
patch_0  32 KB toc + 50 MB gpu   17 材质  29 贴图   ← 基底
patch_1  23 KB      + 17 MB      17 材质   8 贴图   ← blue
patch_2  24 KB      + 18 MB      17 材质   9 贴图   ← orange
patch_3  23 KB      + 17 MB      17 材质   8 贴图   ← white
```

- 四个 patch 的**材质 id 集合完全相同**（17 个，逐个比对相等）⇒ 换 patch = 换外观，Unit 不动。
- 贴图集合两两**零重叠** ⇒ 共享图只写一份，总大小 ≈ 源材质包（103 MB vs 146 MB）。
- 报告：`materialPatches` 4 项、`materialPresetNames` = `["", "blue", "orange", "white"]`。

**还剩的事**（都不影响正确性）

1. ~~管理器详情页把 `Required` 那一行锁成不可取消~~ —— 已做：`MaterialOptionRowViewModel` 里
   `Toggle()` 对基底直接返回、`HiddenActions` 藏掉开关、类型标签显示「基底 / 必装」。
   **部署侧本来就强制带上它**，界面只是别让人做一件做不到的事。
2. `mod rebuild` 端到端跑一遍真实 Mod（要走导入 → 编译 → 部署），确认 `patches.json` 的
   `required` 与选项名在实际 Mod 目录里也长对。**这一条没做**：要往用户库里导入新 Mod，
   属于会产生副作用的操作，得先问。
3. 预设 0 的选项名：现在退回 VPK 名（"…for 材质"），是否改成「模型内置材质」或「原始配色」待定。
4. 恋星milfy 那种"10 族、每族只换 1~5 个槽"的模型：增量形态下产物很小（9 个几 MB 的变体），
   但**它的族其实是 VRM 工具摊平出来的**，语义上不像"几套配色"。要不要给一个上限
   （比如族数 > N 就不拆）是产品问题，先按"忠实展开"走。

---

## 10. L4N 的材质选项**名字**到底从哪来（2026-11-28 查清）

用户反馈"选项太难看懂"是对的：我先前按包内目录猜名字（`blue` / `white`），那是**推断**，不是作者意图。
查过 L4N 的建模文档与实物包之后，真身是这个：

### 10.1 格式

`E:\tmp\ref\L4N-dxvk\runtime\l4n\payload\readme_l4n.txt`（L4N 官方说明）与
`…\payload\left4dead2\neko\mdl_extension.qc`（**给 mod 作者的 QC 示例**）里写着：

```qc
$TextureGroup "材质预设"
{
    { "Body"        "Face"       }
    { "skin1\Body"  "skin1\Face" }
    { "Body2"       "Face2"      }
}
// 需要使用nekomdl才能支持多$TextureGroup
$TextureGroup "衣服颜色" {...}
$TextureGroup "头发颜色" {...}
```

也就是说：**一个 `$TextureGroup` = 一条独立的"预设轴"，轴是有名字的**（`衣服颜色`/`头发颜色`），
每条轴下面若干族 = 这条轴上的几个选项。

但 mdl 的 `skinindex` 表**只有下标、没有名字**（标准 Source 格式就没有字段放它）。
L4N 用 mdl 的 **KeyValues 块**补上这一段 —— 实测恋星milfy 的 mdl：

```
mdlkeyvalue
{
left4neko { "name" "恋星milfy" "name_suffix" "bill" "player_foot" { … } "scale" "1"  }

neko_material_group { "衣服颜色" { i 1 c 2 } "头发颜色" { i 3 c 2 } "眼睛颜色" { i 5 c 2 } "美甲颜色" { i 7 c 2 }}
}
```

- `i` = 这条轴的**起始族下标**，`c` = 族数。milfy 有 10 族：族 0 是默认，族 1..8 被四个轴瓜分。
- 块在文件里的位置：头部 **+312** = 绝对偏移，**+316** = 长度（**含结尾 NUL**，实测 47 字符的块写 48）。
- 块是 **UTF-8** 文本（旧工具可能写 GBK），极少数模型没有这个块（那两个字段是 0）。

### 10.2 三份 L4N 包**没有**这个条目

实测樱羽艾玛 / 橘雪莉 / 二阶堂希罗的 mdl 只有 `left4neko { "name" "namvet" }`，
`neko_material_group` 一个都没有 ⇒ **它们的族在 L4N 里也是匿名的**（菜单只能显示序号）。
所以那三份包里 `blue` / `white` / `orange` 这种目录名已经是"能拿到的最好信息"。

### 10.3 现在的取名顺序

1. `neko_material_group` 声明的组名（族在组里且 `c > 1` 时补序号：`衣服颜色 1` / `衣服颜色 2`）；
2. 没有分组 ⇒ 包内目录名（`white` / `blue`）；
3. 名字在多个预设上重名 ⇒ 全部作废，显示"预设 N"；
4. 基底（一族链里的第 0 族）⇒ 选项名 **「默认配色」**（不再是那串 30 字的 VPK 名）。

实测（`hd2mod vpk presets`）：

```
恋星milfy   族 10 → 预设 1 衣服颜色 1 / 2 衣服颜色 2 / 3 头发颜色 1 / 4 头发颜色 2
                    5 眼睛颜色 1 / 6 眼睛颜色 2 / 7 美甲颜色 1 / 8 美甲颜色 2
樱羽艾玛     族 4  → 1 blue / 2 orange / 3 white（作者没声明名字）
```

---

## 11. 覆盖单位是**轴**，不是"整个模型"（2026-11-28 第二轮修正）

第一版把"每个预设一个 patch"实现成"每个 patch 写满全部槽位"。那样同轴换色确实干净，
但**跨轴一叠加就散架**：用户后来明确说「不必做成互斥的选项」——衣服 1 + 头发 1 应该能同时启用，
而第一版里后启用的那份会把前一份的衣服槽写回默认值。

正确单位是 `neko_material_group` 声明的**轴**：

| 规则 | 为什么 |
|---|---|
| 默认族（第 0 族）覆盖**全部**用到的槽位 | 它是所有东西的默认值，也是别的选项不覆盖时唯一的兜底。它一般不属于任何轴，按轴过滤会让基底变成 0 个材质 |
| 每个变体覆盖**它那条轴换过的槽**（并集），本族没换的槽写回默认族那一份 | 同轴两个选项同时启用时，后部署的能把整条轴盖干净；不同轴的槽位天然不重叠，可以叠加（"回写条目"就是为这个存在的） |
| 与默认族完全一样的族不列出来 | 点下去画面毫无变化，只会让人以为选错了（实测 milfy 第 9 族） |

实测产物（`恋星milfy`，10 个用到的槽 / 4 条轴）：

```
patch_0  unit                    材质 0   贴图 0    190 KB
patch_1  默认配色（required）     材质 10  贴图 17    20 KB   ← 全部槽位
patch_2  衣服颜色 1               材质 5   贴图 6      8 KB   ← 衣服轴 = 5 个槽
patch_3  衣服颜色 2               材质 5   贴图 6      8 KB
patch_4  头发颜色 1               材质 2   贴图 2      4 KB   ← 头发轴 = 2 个槽
patch_5  头发颜色 2               材质 2   贴图 2      4 KB
patch_6  眼睛颜色 1               材质 1   贴图 1      2 KB
patch_7  眼睛颜色 2               材质 1   贴图 1      2 KB
patch_8  美甲颜色 1               材质 1   贴图 1      2 KB
patch_9  美甲颜色 2               材质 1   贴图 1      2 KB
patch_10 模型内置材质             材质 1   贴图 2      1 KB
```

没声明分组的包（樱羽艾玛）自动算成**一条轴**：三个变体各 9 个材质（该轴换过的槽的并集），
互相能把整条轴盖干净；基底 17 个材质照旧。

### 这一轮修掉的三个 bug（都能让"名字全是模型内置材质"）

1. **`VpkPayloadCollector.RewriteReport` 只改写单值 `materialPatch`**，没改 `materialPatches` 数组。
   平铺之后报告自相矛盾（`materialPatch=patch_11` 而 `materialPatches` 还是 `patch_0..patch_9`），
   清单按文件名匹配全部错位 → 名字回落到默认值。
2. **`materialPresetNames` 里的空串被过滤掉了**。它和 `materialPatches` 是逐位对应的，第 0 位天然是空串；
   丢掉之后所有名字整体错位一格（「衣服颜色 2」跑到了第 1 个变体上）。改成 `ReadAlignedStrings`（保位）。
3. **重建时按序号继承旧名字**。一个来源从"1 份材质 patch"变成"1 基底 + 9 预设"之后，旧那行的名字被接到
   新的第 1 份上。现在形状变了就一个字段都不继承（`previousMaterialPatches != MaterialPatchCount`）；
   形状没变时继续继承，用户改的名字不会因为重转就没了。

另外把计数规则收紧：报告给的是**整个来源**的合计，来源只出一份材质 patch 时才写到那一行；
出多份时一律留空（否则基底那行会显示"默认配色 90 个材质"，而它其实只有 10 个），
unit 行也不再带"1 个材质"。
