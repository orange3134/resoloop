# resoloop 詳細資料

人間向けの概要と導入手順は [English README](README.md) / [日本語 README](README_JA.md) を参照してください。この文書には、エージェント向けの操作手順、コマンド仕様、宣言的 apply、取り込み・オフライン解析、Flux-SDK、設計、制約をまとめています。

resoloopは、CodexやClaude CodeなどのAIエージェントがResoniteを

観測 → 実装 → 適用 → 検証 → 解析 → 修正

のループで操作するための非対話CLIです。ResoniteLinkを単純に露出せず、Slot、Component、member、runtime typeという安定した概念へ写像します。v0.1はproject初期化・診断、接続、Hierarchy/検索/inspection、Slot・Component CRUD、Reflection、再利用可能なJSON apply、scene/test artifact、安全な差分収束、Flux-SDK build/hot deploy、ログtailを実装しています。

## Agent reading guide

- [Reflection metadata and caching](#reflection-metadata-and-caching)
- [Declarative apply and recovery](#declarative-apply)
- [Existing content import](#existing-content-import)
- [Offline bundle analysis](#offline-bundle-analysis)
- [Declaration scaffolding and Canvas framing](#declaration-scaffolding-and-canvas-framing)
- [UIX authoring](#uix-authoring)
- [Flux-SDK](#flux-sdk)
- [Known limitations](#known-limitations)

## Architecture

~~~text
Agent / Codex Skills
        │
        ▼
   RLoop.Cli ───────► RLoop.Flux ─────► flux-sdk / FluxSDK.Core
        │
        ▼
   RLoop.Core (models, workflows, IResoniteClient)
        │
        ▼
   RLoop.ResoniteLink (0.13.1 adapter)
        │
        ▼
   ResoniteLink WebSocket ─────────────► Resonite
~~~

ResoniteLink依存はAdapterに隔離されています。上位層は公式ライブラリの生JSONや型へ依存しません。Flux-SDKのコンパイラは再実装せず、CLIと公式programmatic APIを利用します。

## Requirements

- Windows 10/11
- .NET SDK 10
- Resoniteの対象worldでResoniteLinkを有効化
- ProtoFlux利用時はFlux-SDK 1.9推奨
- FluxのReflection用にResonite managed DLL directory

Resonite本体のデコンパイルはビルド・実行の必須依存ではありません。

## Installation

0.1.0はPreview表記のない通常バージョンです。NuGetから導入できます。ソースからビルドする場合は下記の手順を使用します。

~~~powershell
dotnet tool install --global ResoLoop --version 0.2.0
resoloop --version
~~~

通常バージョンの更新:

~~~powershell
dotnet tool update --global ResoLoop --version 0.2.0
~~~

release自動化とnuget.org Trusted Publishingの設定は[docs/RELEASING.md](docs/RELEASING.md)を参照してください。

ソースから検証・package作成する場合:

~~~powershell
dotnet build ResoLoop.slnx -c Release
dotnet test ResoLoop.slnx -c Release --no-build
dotnet pack src/RLoop.Cli/RLoop.Cli.csproj -c Release --no-build -o artifacts
dotnet tool update --global --source .\artifacts ResoLoop --version 0.2.0
~~~

開発中は次でも実行できます。

~~~powershell
dotnet run --project src/RLoop.Cli -- help
~~~

## ResoniteLink configuration

preview.13には[ResoniteLinkセッション探索](docs/DISCOVERY.md)があります。`resoloop discover --json`で候補を取得し、`resoloop status --url auto --json`で一意な候補へ接続できます。複数ある場合は`--session '正確な名前またはID'`で選択します。既定12秒間のUDP通知受信で、ポート総当たりは行いません。通常URLの設定優先順位は維持します。

手動指定する場合はResoniteに表示された現在のportを設定します。portは起動ごとに変わるためハードコードされていません。

~~~powershell
$env:RESONITE_LINK_URL="ws://localhost:12449"
resoloop status --json
~~~

設定優先順位:

1. CLI: --url, --timeout, --command-timeout, --library-path, --texture-transfer
2. 環境変数: RESONITE_LINK_URL, RESOLOOP_TIMEOUT_SECONDS, RESOLOOP_COMMAND_TIMEOUT_SECONDS, RESOLOOP_FLUX_EXECUTABLE, RESONITE_MANAGED_DATA_PATH, RESOLOOP_TEXTURE_TRANSFER
3. カレントディレクトリから親方向で最初の .resoloop.json
4. %USERPROFILE%\.resoloop\config.json

URLがなければRESONITE_LINK_URL_MISSINGを返します。設定例は[examples/resoloop.example.json](examples/resoloop.example.json)です。

## Quick start

自分のプロジェクトをゼロから開始する手順は[docs/QUICKSTART.md](docs/QUICKSTART.md)にまとめています。今後の実装順は[docs/ROADMAP.md](docs/ROADMAP.md)を参照してください。

~~~powershell
resoloop init MyResoniteProject
Set-Location MyResoniteProject
resoloop skills sync --check
$env:RESONITE_LINK_URL="ws://localhost:<current-port>"
resoloop doctor
resoloop validate content/main.json --json
resoloop plan content/main.json --json
resoloop apply content/main.json --json
~~~

AIエージェントからは --json を標準にしてください。

~~~powershell
resoloop status --json
resoloop hierarchy --depth 2 --json
resoloop find --name Cube --json
resoloop inspect Root/MyObject --members --json
resoloop find --name Status --under Root/ResoLoop_Test_Game --direct-children --json
resoloop inspect Root/ResoLoop_Test_Game --component Slider --member SnapPositions --depth 4 --json
resoloop type search Grabbable --json
resoloop type describe FrooxEngine.Grabbable --json
resoloop type describe FrooxEngine.StaticTexture2D --member PreferredProfile --json

$slot = (resoloop slot create --parent Root --name ResoLoop_Test --position 0,1.5,2 --json | ConvertFrom-Json).data.id
$component = (resoloop component add $slot FrooxEngine.Grabbable --set Scalable=true --json | ConvertFrom-Json).data.id
resoloop component set $component Scalable false --json
resoloop inspect $slot --members --json
resoloop slot delete $slot --yes --json
~~~

member payloadを省いた小さな観測には`resoloop hierarchy --under Root --depth 1 --include-components --summary --json`を使えます。必要なsubtreeが分かれば`--under`をそのSlotへ絞ります。宣言したSlotのfieldをnative driverへ接続する場合は`$slot-member:crystal.Rotation`、Componentのfieldには`$member:componentKey.MemberName`を使い、接続前にdriverの型を確認します。[宣言形式](docs/DECLARATIVE.md)と[鍛冶屋テストの改善](docs/BLACKSMITH-FEEDBACK.md)を参照してください。

Reflectionでmemberがlistだと確認できた場合、対応済みのfield/reference要素はJSON arrayで設定できます。たとえばMeshRendererへmaterial providerを割り当てる場合:

~~~powershell
resoloop component set $renderer Materials ('["' + $materialProviderId + '"]') --json
~~~

成功出力:

~~~json
{"ok":true,"data":{"id":"Reso_...","updated":true}}
~~~

自己修正可能な失敗出力（stderr、non-zero exit code）:

~~~json
{"ok":false,"error":{"code":"COMPONENT_TYPE_NOT_FOUND","message":"Component type 'Grabbabl' was not found.","context":{"query":"Grabbabl"},"suggestions":["[FrooxEngine]FrooxEngine.Grabbable"]}}
~~~

Exit codeは、2=引数、3=設定、4=接続、5=not found、6=validation、7=操作、8=timeout、9=外部ツール失敗です。

## Command reference

| Area | Commands |
|---|---|
| Project | init, doctor |
| Connection | status, ping |
| Observe | hierarchy, find, inspect, observe |
| Existing content | import, bundle summary/tree/find/inspect/refs/extract/collect-dependencies |
| Slot | slot create, slot set, slot delete --yes |
| Component | component list/inspect/add/set/remove |
| Reflection | type search, type describe, type query, type check |
| Declarative | validate, plan/diff, apply [--prune --yes], scene summary, capture, test |
| Flux | flux status/check/build/watch/deploy/deploy-manifest |
| Diagnostics | doctor, logs |

全オプションは `resoloop help`、事故に関係する詳細は `resoloop help apply` / `resoloop help diff` で確認できます。hierarchyのdefault depthは2、findは8です。大規模worldでは `find --under` / `--direct-children` と `inspect --component` / `--member` を優先し、depth -1は避けてください。削除は --yes 必須で、Root削除は常に拒否されます。statusの `connectionId` はResoniteLink接続ごとの診断情報です。生成コンテンツのcheckpointは `worldSessionId` が一致する場合に保存IDを照合し、ワールドが変わった場合や同一性を確認できない場合は保存したpathやComponentの証拠から再解決します。

## Reflection metadata and caching

Reflectionは `type query --request FILE.json --json` で必要なmemberとenum候補を一括取得できます。要求形式は `schema describe reflection --json` で確認できます。保存した型定義はResonite・ResoniteLinkのバージョンとAdapter/Coreビルドが一致すれば、期限なしでcheck・diff・apply・値変換にも利用します。ローカル接続のポート変更では失効しません。`verified: true` はバージョン一致で信頼した結果も含み、`source: version-cache` と元の観測時刻で区別できます。`--refresh` は実機から更新、`--cache off` はディスクを読み書きせず実機照会、`--cache-dir DIR` は保存先の指定です。MOD/DLL構成を変えた場合は更新してください。ID・現在値・参照先は毎回実環境から確認します。`type check --manifest FILE.json --brief --json` はstrict検証を利用しますが、diff/apply直前の重複チェックは不要です。[設計・実測結果](docs/REFLECTION-EFFICIENCY.md)を参照してください。

## Declarative apply

[examples/agent-test.json](examples/agent-test.json)を参照してください。

~~~powershell
resoloop diff examples/agent-test.json --brief --report artifacts/plan-01.json --json
resoloop apply examples/agent-test.json --json
~~~

Material、家具、照明、ReflectionMaterial、TouchButtonを含むnestedな実例は[examples/house-world.json](examples/house-world.json)です。

~~~powershell
resoloop apply examples/house-world.json --json
~~~

schema v1では、top-levelに `schemaVersion: "1"`、`ownership.key`、root `slot.key`が必要です。ownershipごとのstateは既定でproject内の `.resoloop/state/<ownership>.json` に保存され、途中経過もcheckpointされます。このdirectoryは `resoloop init` が生成するignore設定によりversion controlから除外されます。

`children` でSlot階層を宣言できます。SlotとComponentの明示的 `key` はrename、親変更、セッション変更後の再解決に使われます。stable Slotの親変更はIDを維持する`relocate`、stable Componentの親Slot変更は作成・参照再解決・旧Component削除としてplan/applyされます。ResoniteLinkがlist要素を削除できないため、`fields`直下に宣言したlist memberの要素数が実機より少ない既存Componentと、宣言の`type`が変わったkeyのComponentも、同じSlotでの作成・参照再解決・旧Component削除（planの`recreate`）として扱います。syncObject内などの入れ子のlistはこの作り直しの対象外で、短く宣言しても収束は保証されません。同じSlotに同型Componentを複数宣言する場合は、それぞれにkeyが必要です。`identityFields`へ不変な管理memberを指定でき、managed reference topologyもstateへ保存されるため、同型Componentの挿入後も再接続時に誤接続せず再解決できます。`fields`は毎回収束させる値、`initialFields`はComponent新規作成時だけ設定してruntime dataを上書きしない値です（list memberの要素数を減らす再applyや`type`を変える再applyではComponentを作り直すため、初期値に戻ります）。`managedFields`はresoloopが収束させるposition/rotation/scaleを限定し、`preserveWorldTransform`は既存Slotの現在のlocal transform値を保持します。親変更時は`relocationTransform: "local"`が既定で、`"world"`なら旧world transformから新しいlocal transformを計算して以後保持します。装備などでruntime親が変わるitem rootには管理Component証拠と`runtimeRelocatable: true`を宣言できます。保存path消失時は一意な証拠でのみ再解決し、移動中のplan/applyはmutation前に停止します。planのrelocate理由にも選択したpolicyが表示されます。key変更時は`migrateFrom`でworld objectを作り直さずstateを移行できます。fieldから `$slot:key`、`$component:key`、`$member:key.MemberName`、`$asset:key` を参照でき、forward referenceも利用できます。旧 `$ref:key` も互換です。vector、quaternion、colorはJSON array/objectがcanonicalで、従来のcomma stringも互換入力として受理されます。

`inspect`、`slot`、`component`、`item audit`でもstable selectorを使用できます。例: `resoloop component inspect '$component:controller' --state .resoloop/state/item.json --json`。raw IDは接続単位、stable selectorはstateのpath、型、identity、reference topologyから現在のIDへ再解決されます。

preview.10後のsourceではcheckpoint schema 2にSlot名の配列を保存し、`/`・`\`・前後空白を含む名前を保持します。厳密指定の例はPowerShell `resoloop slot inspect 'path:["Root","A/B"," Label "]' --json`です。同名兄弟は初回validationで拒否します。旧stateは次回保存時に移行しますが、旧版CLIはschema 2を読み込めません。宣言schemaは`"1"`のままです。UIXの参照切り替え、checkpoint競合、画像の市松模様の調査は[test14改善記録](docs/UIX-TEST14-FEEDBACK.md)を参照してください。

include、parameter/variable、prototype/instance、repeat、asset、camera、assertionの仕様は[docs/DECLARATIVE.md](docs/DECLARATIVE.md)にまとめています。house fixtureは3ファイルへ分割し、22個のboxと4本のtable legをprototype化しました。展開結果69 Slot・148 Componentを維持したまま、宣言量は46,178 byteから42,430 byteへ8.1%減っています。

`validate` は接続なしのschema・値形状・key・参照検査、`validate --strict` は接続先のruntime Reflectionを使ったComponent/member検査です。`plan` はworldを変更せずcreate/update/no-opを列挙します。既存rootを初めて管理対象へ取り込む場合、inspectとplanで完全一致対象を確認してから一度だけ `--adopt` を付けます。stateがある通常の再適用では不要です。

`initialFields` に書いた stable selector も、checkpoint の Component 照合条件になります。実行中に別の Component が参照先を変える場合は、駆動元の結線だけを宣言してください。確認済みの駆動元と受け側の参照が同じ宣言にある場合、strict 検証、diff、apply は変更前に停止します。旧 checkpoint の参照条件を外すときは、diff で既存の Component を再利用できることを確認してから apply してください。`observe` と Flux binding は、apply で更新した checkpoint を使います。

~~~powershell
resoloop plan content/main.json --json
resoloop diff content/main.json --changes-only --json
resoloop diff content/main.json --deletes-only --json
resoloop apply content/main.json --profile --json
resoloop diff content/main.json --json
resoloop scene summary content/main.json --output artifacts/scene.json --json
resoloop capture content/main.json --camera main --output artifacts/main.svg --json
resoloop capture content/main.json --camera main --output artifacts/main.jpg --json
resoloop test content/main.json --json
~~~

`resoloop diff content/main.json --deletes-only --json` で削除予定を確認します。再読込後の apply で対象を確認できず保存 ID が空になった場合、同じ場所に後から作られた同名の Slot や同型の Component は、そのキーの削除候補に入りません。候補にない対象は、チェックポイントを残したまま実物と所有範囲を確認してください。

applyの最終JSONはstdout、進捗はstderrへ分離されます。plan/diffのJSONは常に全変更を `changes` 配列へ分離し、`--changes-only` / `--creates-only` / `--deletes-only` / `--summary` は `operations` の表示量だけを絞ります。`--prune --yes`はstaleな親Slot配下を1回の親削除へ集約します。機械処理できる進捗が必要なら `--ndjson-progress`、表示を抑えるなら `--quiet` を使います。`--timeout` は各ResoniteLink request、`--command-timeout` はcommand全体のdeadlineです。Ctrl+Cやdeadlineで中断した場合はstate fileと完了件数が報告され、同じapplyで再開できます。

### Generated-content labels

resoloop が生成する作業ルートには `FrooxEngine.AI_GeneratedContent` を自動で付与し、`Source` に実行中のツール名とバージョン（例: `[resoloop 0.1.0]`）を記録します。宣言ツリー内の持ち運び・装備用ルートにも同じタグを付与します。

### Saved assets and Component recovery

ワールド保存・再読込後は、state の `assetFields` に記録した `$asset:` 宣言が一致する場合、import 済みアセットの `resdb:///` URL を保持します。記録のない旧 state で対応関係を確認できない場合は、変更前に `APPLY_ASSET_MIGRATION_UNVERIFIED` で停止します。アセットの実体を確認し、manifest の asset source に検証済みの保存先 URI（例: `"source": "resdb:///…"`）を明示してから `diff` を再実行してください。変更済みの宣言だけで対応を推測したり、state を削除して検査を回避したりしないでください。フィールド書き込み前に古いアセット対応の証拠を無効化します。書き込みが中断した場合は checkpoint を保持し、同じ manifest で再実行します。

If the saved Component ID disappears and another same-type Component remains, plan/apply stops with `STABLE_COMPONENT_AMBIGUOUS` before mutation when the world session matches or when the world session is unknown and the observed Slot ID is unchanged. It never adopts that candidate by type or position. Preserve the checkpoint and verify the missing binding; after a deliberate removal, back up state and remove only the confirmed stale Component key so apply can create a new managed Component.

再読込後に参照から Component を探し直すとき、`diff` と `apply` は現在の展開済み宣言にも残る stable selector のメンバーを照合に使います。参照先は前回の checkpoint に保存した値で照合します。照合条件を減らした結果、残っている同型 Component を一意に特定できない場合は、変更前に `STABLE_COMPONENT_AMBIGUOUS` で停止します。更新した宣言を安全に apply した後、その checkpoint で `observe` や Flux binding の参照を解決してください。

### List shrink and recreation

ResoniteLink は list の要素を削除できません。`fields` 直下の `MeshRenderer.Materials` などの list member を実機より短く宣言すると、`diff` は `recreate` を示し、apply は同じ Slot で Component を作り直します。宣言の `type` を変えた key も、Component の型はその場で変えられないため同じく作り直します。syncObject 内などの入れ子の list は作り直しの対象外であり、短く宣言しても収束は保証されません。宣言した field で新しい Component を作って list を確かめ、管理 Component の参照を張り替えてから、旧 Component を `--prune` なしで削除します。新しい Component では、`initialFields` は宣言の初期値に、宣言していない member は型の既定値に戻ります。apply が読んだ範囲で、旧 Component を管理 Component の宣言済み参照以外が参照している場合は変更前に `APPLY_LIST_SHRINK_REFERENCED`、runtime が置換先の list を宣言より長いまま残す場合は、旧 Component を削除する前に `APPLY_LIST_SHRINK_NOT_CONVERGED` で停止し、安全に取り消せる置換先だけを削除します。既に参照されている置換先や旧 Component が消えている場合は置換先と checkpoint を残します。中断した作り直しを同じセッションで再開できない場合は変更前に `APPLY_RECREATE_INTERRUPTED` で停止します。エラー固有の `recovery` と suggestions に従い、原因を直さない再実行は避けてください。apply 前の `resoloop test` は、`diff` が `recreate` を計画した場合も現在存在する Component を検査します。

## Existing content import

```powershell
resoloop import Root/WorldRoot --output artifacts/worldroot-import --url ws://localhost:PORT --command-timeout 600 --json
resoloop diff artifacts/worldroot-import/manifest.json --summary --profile --report artifacts/import-plan.json --json
# Optional: split a large observation into hashed groups sharing the same keys/state.
resoloop import Root/WorldRoot --output artifacts/worldroot-split --split-slots 256 --url ws://localhost:PORT --command-timeout 600 --json
```

`import` reads the exact subtree, Reflection and captured external dependency IDs. It writes a literal `origin: existing` manifest, an immutable `snapshot.json` containing all observed Slots/Components/members and type capabilities, `state.json` for edit baselines, and `report.json` for limitations. Names (including duplicate siblings), transforms, runtime values, unknown Components, external references and existing tags are preserved. Import never adds `AI_GeneratedContent`. Re-import requires a new directory and never overwrites prior edits or observations. Keep all four files together; this is an observation and management bundle, not a portable world/asset backup.

The initial `existing.changes` is empty: **diff reports zero changes even when runtime-owned values evolve**. To edit, find the exact Component key and baseline in `snapshot.json`, verify its current Reflection, and add only the desired fields to `manifest.json`, for example `"changes": { "c000042": { "Intensity": 2 } }` (replace the example key/member with the verified target). Run `diff` and review the one-field update before `apply`. Successful edits update local baselines; a concurrent world-side edit produces `IMPORT_EDIT_CONFLICT`. Interrupted writes can be retried with the same declaration; apply re-inspects each written value. Checks and writes are not atomic.

P1 also records reference edges and external dependencies in `snapshot.references`. Use `existing.referenceChanges[REFERENCE_KEY]` to select an imported `component`, `slot`, `member`, `slotMember` or `external` target (or `null` to disconnect). For example, `"referenceChanges": { "r000003": { "kind": "member", "key": "c000012", "path": [{"member":"Values"},{"index":1}] } }` selects a nested member; `{"kind":"external","key":"e000002"}` selects a captured dependency without owning or editing it. Replace example keys/paths with verified observations from this bundle. Paths use literal member names, indices or dictionary keys, never dotted-string parsing. New assignments require Reflection-proven type compatibility. Writes support direct references, partial SyncObjects and unchanged-length reference lists; list element IDs/order are verified, and unrelated references are preserved. Conflicts stop before mutation; opaque external targets can be retained but cannot be newly assigned. See [reference management and verification](docs/EXISTING-REFERENCES.md).

Use `existing.slotChanges` for explicit `Position`, `Rotation`, `Scale`, `IsActive`, `IsPersistent`, `Tag` and `OrderOffset` edits, for example `"slotChanges": { "s000042": { "Tag": "${0}:literal", "IsActive": false } }`. Transforms are local; Rotation is a normalized quaternion. Empty Tag text clears it (an unset runtime Tag may be null). Only requested attributes are sent, after baseline/current/desired checks; omitted runtime values are preserved. Name and Parent changes remain unsupported in this import workflow.

`--split-slots 256` writes a schema-3 snapshot index plus hashed files in `snapshot/`. Keys share one namespace across all parts, so forward references resolve without copying IDs. Optional `existing.editFiles` lists relative JSON files containing `schemaVersion: 1`, matching `ownershipKey` and `snapshotSha256`, and any `changes`, `referenceChanges` or `slotChanges`. Duplicate edits fail rather than overriding one another. Parts are literal, are bound to one import and use its single state; they are not independent imports. Keep the entire directory together. See [split bundles and Slot editing](docs/EXISTING-BUNDLES-SLOTS.md) for examples and verification.

Unsupported containers, events and unknown types remain observation-only. Existing imports cannot create, recreate, prune, move or auto-tag content. They require a matching world-session announcement (UDP discovery), fresh instance IDs, parent relationships and types. Changed sessions stop with `IMPORT_SESSION_CHANGED`; missing/ambiguous bindings are reported and edits to affected targets stop. No duplicate-name/ordinal fallback is used. Re-import after a world restart, and review any pending edits before transferring them; keys from different bundles are not interchangeable. P0 and single-file P1 snapshots remain readable. Imported state is dedicated to this workflow and is not a generated-content `--state` file for primitive stable selectors.

See [existing import contract and verification](docs/EXISTING-IMPORT.md) and [ResoniteLink issue drafts](docs/RESONITELINK-IMPORT-ISSUES.md).

## Offline bundle analysis

Imported content can be investigated offline with `resoloop bundle summary|tree|find|inspect|refs`. For example, `resoloop bundle find artifacts/worldroot-split --text EnemySpacing --json` searches saved member names/values, and `resoloop bundle refs artifacts/worldroot-split --key c000123 --direction in --json` traces recorded incoming references (replace the example key). `bundle collect-dependencies` saves bounded external observations without expanding edit ownership; `bundle extract` writes a source-backed analysis excerpt. See [offline analysis and dependency capture](docs/BUNDLE-ANALYSIS.md) for limits, session requirements and examples. These commands are included in version 0.1.0.

## Declaration scaffolding and Canvas framing

New declarations can start from an offline structural scaffold. Inspect only the schema section you need; examples come from the parser DTOs. Provider scaffolds contain no visual settings.

~~~powershell
resoloop manifest scaffold --key panel --output content/panel.json --json
resoloop schema describe camera --json
resoloop manifest scaffold --kind provider --key front-material --type '[FrooxEngine]FrooxEngine.UI_UnlitMaterial' --output content/front.node.json --json
resoloop validate content/panel.json --json
# After appending the provider node, designing and applying the panel:
resoloop capture content/panel.json --frame '$slot:canvas' --view front --output artifacts/front.jpg --json
resoloop capture content/panel.json --frame '$slot:canvas' --view rear --output artifacts/rear.jpg --json
~~~

`--frame` requires the exact Slot containing one live planar Canvas, and uses its collider plus ancestor transforms. It preserves content scale; overflowing children, curved geometry, mirrored scales and occlusion require an explicit camera. `validate`/`diff` return conservative identity warnings for same-type Components sharing a Slot; separate named providers avoid this ambiguity for new content. See [authoring assistance](docs/AUTHORING-ASSISTANCE.md) for contracts and verification.

## Blender modeling

`resoloop blender find`、`blender run SCRIPT.py`、`blender export FILE.blend`で、背景Pythonによるモデル制作からResoniteへのimportまで進められます。BlenderはPATH登録なしでも検出でき、事前に起動しておく必要はありません。同梱の`resonite-blender`スキルは造形、VR向け資源設計、静的meshのUV・法線・texture・materialのimportを扱います。未インストールの場合はユーザーの許可を確認し、CLIが勝手にインストールすることはありません。

exportはレビュー可能なapply bundleを新しい出力directoryへ生成します。この時点ではrenderやworldの変更は行いません。

~~~powershell
resoloop blender find --json
resoloop blender run modeling/model.py --arg=artifacts/prop.blend --json
resoloop blender export artifacts/prop.blend --output content/prop-v1 --name Prop --parent VERIFIED_PARENT --json
# 独立した部品・pivotと、対応する直接接続PBR data画像を保持する場合
resoloop blender export artifacts/prop.blend --output content/prop-v2 --name Prop --parent VERIFIED_PARENT --preserve-hierarchy --pack-pbr --json
resoloop validate content/prop-v1/model.apply.json --strict --json
resoloop diff content/prop-v1/model.apply.json --state .resoloop/state/prop.json --json
resoloop apply content/prop-v1/model.apply.json --state .resoloop/state/prop.json --json
~~~

`modeling/model.py`は自分のprojectの制作script、`VERIFIED_PARENT`は現在のworldで確認した親Slotに置き換えます。`--preserve-hierarchy`は部品の階層とpivotを保持し、`--pack-pbr`は対応する直接接続のPBR data画像をResonite向けにまとめます。検出pathの上書き、texture packing、対応shader、テスト手順と制約は[Blender workflow](docs/BLENDER.md)を参照してください。

UVを持つn-gonと、生成・編集された画像bufferの現在のpixelに対応しています。Blender 5でも接線計算後にUV座標とrender-activeを先頭にしたチャンネル順を保持します。未修正版でUVが破損したbundleは自動修復されないため、元の`.blend`から新しい出力ディレクトリへ再exportしてください。textureのcolor profileは`resoloop type describe FrooxEngine.StaticTexture2D --member PreferredProfile --json`で実行環境のenumを確認します。item auditが返す外部参照候補と未使用allow指定も確認してください。[制作テストの改善と検証](docs/BLENDER-FEEDBACK.md)に記録があります。

ResoniteはtextureとaudioのファイルをResonite自身のホストで開きます（meshはCLIが内容を送ります）。WindowsのResoniteにWSL2上のDev Containerや別PCからapplyすると、CLIのパスをResoniteが開けず、新規textureの取り込みが`REQUEST_TIMEOUT`（Resoniteは約50秒後に失敗を返すため）か`ASSET_IMPORT_FAILED`で止まります。この構成では`--texture-transfer data`（環境変数`RESOLOOP_TEXTURE_TRANSFER`、`.resoloop.json`の`textureTransfer`）を使うと、CLIが画像を復号して画素を送ります。既定は`file`です。読めない形式は`ASSET_TEXTURE_UNDECODABLE`でワールドを変える前に止まり、audioは`data`でもファイルで取り込むため、plan/diffが`ASSET_AUDIO_FILE_TRANSFER`を警告します。対応形式、エラー、実機での比較は[テクスチャの転送方式](docs/TEXTURE-TRANSFER.md)にあります。

新しいexportはproviderを名前付きSlotへ分け、中断したapplyからの復旧に備えます。既存のroot直下provider配置を保つには`--legacy-root-providers`を使用できます。strict validation、nested SyncObjectの差分、Slot fieldの観測、geometry／partial／pivotのbounds区別は後述の観測・検証手順に従います。[時計塔・戦車テストの改善](docs/CLOCKTOWER-FEEDBACK.md)も参照してください。

制作では要求する見た目を先に満たし、不要な重複などを省いて資源量を調整します。モデル単体の合否にセッション全体のFPSを使わず、モデルに帰属するgeometry、material、画像などを評価します。制作のためにBlenderで最終renderを実行することは必須ではありません。

## UIX authoring

同梱の`resonite-uix`スキルは共有Assets、Layout metrics、fitting、scrolling、入力状態、階層移行を扱います。既存UIX Slotは移動先のComponentを準備してからrelocateし、新しいComponent keyはprune予定のIDを再利用しません。スキルのreference配布と利用者編集の保護は後述のCodex Skillsを参照してください。

~~~powershell
resoloop uix audit '$slot:panel' --state .resoloop/state/panel.json --depth 6 --max-slots 128 --json
resoloop validate examples/uix-responsive.json --strict --json
~~~

UIX auditはread-onlyの部分的な構造観測です。計算後のsizeはunknownのままで、texture/material設定やButton color driverが確認できても画像の読込・描画成功は保証しません。`--strict`はwarningも失敗として扱います。[responsive example](examples/uix-responsive.json)は共有font、等幅card、複数fieldを一時変更して復元するprobeを示します。`set-members`と明示的な展開上限は[宣言形式](docs/DECLARATIVE.md)、検証済みの挙動と残る課題は[UIX feedback](docs/UIX-FEEDBACK.md)を参照してください。

schema 2のexact Slot名保持、同名兄弟・不正assetの事前検証、ライフサイクル変更後の参照再検証、checkpointの単一writerとreaderの共存、市松模様を圧縮設定だけに帰因させない調査結果は[test14改善記録](docs/UIX-TEST14-FEEDBACK.md)にまとめています。

### 構造レシピと要約出力

`uix recipe list`、`uix recipe describe NAME`、`uix recipe export NAME --output NEW_FILE.json`は接続不要です。button・boolean-state・scroll-content・value-state・text-input・toggle・choice・sliderを通常のprototypeとして配布します。色、形、文字、寸法、押下表現を固定せず、引数と接続口で利用側の任意の構成と接続します。choiceのselected出力からタブ、bool状態から開閉パネルも構成できます。[接続例と制約](skills/codex/resonite-uix/references/recipes.md)、[検証雛形](skills/codex/resonite-uix/references/control-verification.md)を参照してください。dropdownのフォーカス・外側クリック・キーボード操作は追加の実装が必要です。

`--brief`を付けたdiff/planは変更対象・理由を一度だけ出力し、`--summary --brief`なら件数のみになります。UIX auditはSlot観測の全件列挙を省き、問題・打切り・partial状態を保持します。testは失敗または構造確認のみのケースを表示します。applyの進捗は抑制しますが、`--ndjson-progress`の明示指定は維持します。未対応の結果型は従来のdataを返します。

`--report NEW_FILE.json`は省略前の成功/エラーJSONを保存します。既存ファイルを拒否し、接続/変更前に出力先を確保します。brief/report利用時は`--json`なしでもJSON出力になります。通常のJSON形式は変更しません。既存の`--summary`単独では従来どおりchanges配列が残ります。

diff/planはofflineとruntime Reflectionの検証を内部で実行します。通常の変更ループでvalidateの両モードを先に重ねる必要はありません。単独validateはオフライン作業や診断用に維持し、apply直前の再検証も維持します。要約表示によって検証・観測範囲や削除の`--yes`要件は変わりません。

### Direct recipes and batched observation

~~~powershell
resoloop uix recipe list --json
resoloop uix recipe describe button --json
resoloop uix recipe describe text-input --json
resoloop uix recipe export button --output content/recipes/button.json --json
resoloop diff content/main.json --brief --report artifacts/plan-01.json --json
resoloop apply content/main.json --brief --json
resoloop uix audit '$slot:panel' --state .resoloop/state/panel.json --brief --report artifacts/audit-01.json --json
~~~

For new content, declare `{"$recipe":"button","$with":{"key":"accept","rect":{}}}` directly in `children`; no include/export is needed. Generated keys use `uix-button--accept` as their prefix. Exported prototypes remain supported for pinned editable wiring; their existing keys do not change. See [Structural recipes](skills/codex/resonite-uix/references/recipes.md) for parameters and ports. Recipe export and reports require new filenames. `--brief` reduces displayed evidence, not validation: diff already performs offline and runtime checks, and apply repeats preflight against the current world. Standalone validate remains useful for offline authoring or diagnosis. Full reports preserve the existing JSON format.

Batch known managed fields with `resoloop observe '$member:state.Value' '$member:toggle.TargetValue' --state STATE --json`. This read-only command accepts up to 64 selectors and returns typed values and reference IDs, failing if any selected field is missing. It uses normal stable re-resolution after reconnect. Cross-Component values are sequential observations, not an atomic snapshot.

## Flux-SDK

処理を実装する前に、目的に合う既存ComponentをReflectionで確認します。直接的で読みやすく実現できるならComponentを優先し、Componentでは実現できない処理や回りくどい構成になる部分にはFluxを使います。併用も可能です。Slot数・Component数に加え、同期範囲、出力の制御権、後からの読みやすさを比較します。[明るさスライダーの比較と評価](docs/PROTOFLUX-BRIGHTNESS-STUDY.md)に具体例を記録しています。

[遅延して閉じるドア](docs/DELAYED-DOOR-STUDY.md)は、押下時の期限書き込みと表示にComponent、時刻の加算・比較に7ノード、ホスト限定の起動時初期化に5ノードのFluxを使う併用例です。再操作では期限を上書きし、古い閉鎖処理を残しません。保存期限とワールド時刻の寿命を揃えるため、起動時に期限を0へ戻します。実機での時間経過プローブと、未確認の操作・同期・保存再読込を分けて記録しています。

[慣性マーカー](docs/INERTIAL-MARKER-STUDY.md)は、LocalUpdateで継続計算する対照例です。操作設定を共有し、各ユーザーのStoreで速度・位置を積分してローカル表示をDriveします。操作・表示はComponent、運動計算とホスト限定の初期化は別々のFluxにしています。

[使用者が計算する共有版](docs/SHARED-INERTIAL-MARKER-STUDY.md)では、STARTを押した使用者をUpdateに指定し、位置・速度を共有フィールドへWriteします。同じ運動でも目的によって実行者と状態の置き場所が変わる比較例です。操作は誰でも可能で、ユーザーから複数人試験で問題なしとの評価を受けました。参加・退出や保存再読込など個別条件の実施範囲は評価記録で区別しています。

[順序が必要な試行カウンター](docs/ORDERED-ATTEMPT-STUDY.md)は、条件付きWriteを試した後、成功・スキップ・失敗のいずれでも試行を記録する対照例です。2つの処理をつなぐSequenceを1個だけ使い、記録やリセットの依存するWriteは`bind _uniqueName = (Target <- value).OnWritten;`で接続します。6ケースの実機プローブと、実際のボタン操作の評価を分けて記録しています。

~~~powershell
dotnet tool install --global Papaltine.FluxSDK --version 1.11.0
$env:RESONITE_MANAGED_DATA_PATH="D:\Users\star_\AppData\Local\RESO Launcher\profiles\profile1\Game"

resoloop flux check examples/flux/ResoLoopHello.pg --project examples/flux --json
resoloop flux node search DynamicImpulse --json
resoloop flux node describe DynamicImpulseTrigger --json
resoloop flux build examples/flux/ResoLoopHello.pg --project examples/flux --json
resoloop flux deploy --project examples/flux --module ResoLoopHello --parent ResoLoop_Test --json
resoloop flux validate-manifest examples/flux/resoloop.flux.json --json
resoloop flux deploy-manifest examples/flux/resoloop.flux.json --json
resoloop flux watch examples/flux/resoloop.flux.json --json
~~~

`.pg`に対するbuild/check/watchは既存Flux-SDK CLIをラップします。`flux node search/describe`はFlux-SDKの通常metadata出力を、同名nodeをfull identity別に保持したversioned catalogへcacheします（1.9.0の`froox-docs --json`は同名keyで失敗するため使用しません）。`flux validate-manifest`は接続せずにJSON shape、source、dependency、module portとbindingの一対一対応を検査します。JSON module manifestに対するwatchは依存順に成功buildだけを再deployします。`$slot:key` parentはworld stateから現在session向けに検証・再解決されます。moduleの `bindings` ではFlux input名を `mode: "source"`、output名を `mode: "drive"` として `$slot:key` / `$component:key` / `$member:key.MemberName` へ接続できます。driveはmember targetだけを受け付けます。明示したCLI `--state` はcurrent directory基準、manifest内の`worldState`、`source`、`deployState`はmanifest基準です。Fluxの`int`/`int32`/`System.Int32`、`bool`/`System.Boolean`などのscalar aliasは同じ型として照合します。IDはworld stateのcomponent index、管理member、`identityFields`を使って再解決されます。source signatureの未結線port、方向・型不一致、Flux-SDK 1.9.xのinterface global inputはbuild/deploy前に、build成功後の0 nodeはdeploy前に構造化エラーになります。deployはFlux-SDK 1.11 の Loader.Deployを利用し、deploy先の`parentSlotId`と、再観測した実module childの`moduleSlotIdBefore` / `moduleSlotIdAfter`、解決済みbinding、checkpoint recoveryを返します。`doctor`は最小check/build probeでmanaged-dataの明示pathまたは自動発見が実際に成功するか確認します。

Flux-SDK 1.11 は宣言名に `.pg` を付けたスロットを作成します（例 `ResoLoopHello.pg`）。同じ親に 1.9 形式の `ResoLoopHello` が残っている場合、二重に実行されるのを防ぐためデプロイ前に停止します。既存のスロットと配線を確認し、古いモジュールを移行してから再実行してください。

`resoloop doctor --library-path DIR --json` で DLL の探索先を指定できます。`resonite-managed-data` のプローブが失敗したら、メッセージに出た DLL と探索先を確認してください。SDK の全文が必要な場合は、同じ SDK・環境・実効パスで実在する小さな `.pg` に対して `resoloop flux check <file.pg> --json` を実行し、失敗時の `error.context.stdout` と `error.context.stderr` を読みます。`doctor --project DIR` を使った場合は、DIR に移動するか、実効の `--library-path` を絶対パスで渡してください。

#### Flux managed data and catalog

`flux node search` と `flux node describe` は、`--library-path DIR` または設定で明示したディレクトリについて、SDK 版、解決したディレクトリ、および直下にある `.dll` の名前・解決したリンク先・サイズ・最終更新日時（UTC）を使ってキャッシュを選びます。拡張子の大小文字は問いません。これらの値が変わるファイルの置換・追加・削除やリンク先の変更では再生成します。生成した結果は、DLL の状況が引き続き一致したときに保存します。`FLUX_NODE_CATALOG_INPUTS_CHANGED` が出たら、DLL の更新が終わってから同じコマンドを実行してください。

同じパス、サイズ、記録時刻を持つ差し替えや、SDK が設定ディレクトリ外から読み込む DLL は、この指紋で検知できないことがあります。再生成するには `resoloop flux node search QUERY --library-path DIR --refresh` を使います。SDK が自動探索した DLL のパスと一覧は取得できないため、自動探索時と指紋を確定できないときは毎回生成し、永続キャッシュのパスは表示しません。

`doctor` の `flux-node-comparison` は任意の警告項目です。接続先の Resonite 版は `resonite-connection` に表示し、ローカルの項目には設定した DLL パス、読める `Build.version`、代表 DLL の属性を表示します。DLL と版ファイルは別々にコピーできるため、表示された値から DLL の新旧や互換性は判定できません。同じ範囲の完全なノード一覧を接続先から取得できると確認できていないため、比較結果は理由付きの未判定になります。

弾、標的、エフェクトなど多数の同型オブジェクトは、各templateへ完全なFlux graphを複製せず、template側を不可避なDriverやadapterだけに留めます。instance stateは`Projectile/Active`のような型付き・名前空間付きDynamicVariableへ置き、上限付きpoolを1つのcontroller moduleから走査、確保、更新、完全reset、再利用します。これによりpool数を増やしてもProtoFlux module数とdeploy costが比例増加しません。[PooledProjectiles.pg](examples/flux/PooledProjectiles.pg)と[manifest](examples/flux/pooled-projectiles.flux.json)が最小例です。

`flux deploy-manifest`の再実行では、source/依存hashと各binding名・方向・実際の接続先を確認し、一致すればワールド再読込後もmoduleを保持します。IDが同じでも配線を観測し、入れ替わった接続や曖昧な構造をno-opにはしません。`moduleSlotIdBefore` / `moduleSlotIdAfter`と各moduleの`reason`で結果を確認してください。0.2.0のbinding付きstateからは一度再deployが必要です。検証不能な構造も再deployになるため、保持したいruntime stateがある場合は退避してから実行します。[判定と互換性の詳細](docs/DECLARATIVE.md)を参照してください。

保存・配布するGrabbableは、保存前に参照閉包を監査できます。

`AudioClipPlayer.playback`などのSyncPlayback memberは型情報を保持するため、`in Rain: SyncPlayback element`へ`$member:player.playback`で接続できます。PlaybackノードがIPlayableを要求する場合は、Reflectionで実装を確認したうえで`ObjectCast<SyncPlayback,IPlayable>`を使います。

~~~powershell
resoloop item audit Root/ResoLoop_Test_Teleporter --strict --json
resoloop tool audit '$slot:tool-root' --state .resoloop/state/tool.json --depth 16 --json
~~~

`item audit`はroot以下のSlot、Component、member IDを閉包として収集し、外部参照をrequired world element、Flux external、runtime context、明示許可へ分類します。保存後に切れる参照は`ITEM_NOT_PORTABLE`、runtime contextはwarningです。意図した依存だけを`--allow-external`で許可し、Flux moduleとbinding targetもGrabbable root内へ置いてください。

engine既定shader/font/materialのようにsession IDが変わる意図的な外部依存は、監査結果を確認したうえで`--allow-external-role TextRenderer:Font`のような正確な`Component:MemberPath`で許可できます。これはengine既定を型だけで推測せず、レビュー済みの参照roleをstableに許可する仕組みです。

roleは単純型名、`Namespace.Type`、`[Assembly]Namespace.Type`、正確なComponent IDに対応します。型指定は一致する全Component、ID指定はそのsessionの1個だけが対象です。`externalRoleCandidates`から対象確認済みの完全修飾roleを選び、`unmatchedExternalRoles`／`ITEM_ALLOW_ROLE_UNUSED`で無効な指定を確認してください。未使用指定はwarningとなりstrict監査に失敗します。外部shaderの自動許可は行いません。

enumなどの非Component型はassembly名が必要な場合があります。`type describe COMPONENT --member FIELD --json`はReflectionのvalueTypeを使用し、Nullableを解除して型定義・enum値を返します。例は`FrooxEngine.StaticTexture2D --member PreferredProfile`です。assemblyや数値を推測する必要はありません。

`tool audit`はRawDataTool.TipReference、左右GripPoseReference.HandSide、および各poseのlocal Z+とtip方向の内積を検査します。geometryが合格してもPrimary actionのruntime smoke checkは別途必要です。

## Codex Skills

skills/codexには次のworkflow Skillがあります。

- resonite-build: 観測から編集・Reflection・検証・修正までの統合ループ
- resonite-uix: 共有Assets、Layout、入力・状態保持、UIX階層移行と見た目の検証
- resonite-debug: read-first診断
- resonite-inspect: コンテキストを浪費しない観測
- resonite-blender: Blenderの検出・背景Python制作・VR資源設計・mesh/UV/texture/materialのimport。[制作手順とCLI例](docs/BLENDER.md)
- resonite-flux: ProtoGraph check/build/deploy

`resoloop init` はResoniteコンテンツproject限定のskillsとして、対象projectの `.agents/skills/` へこれらを自動的にインストールします。

~~~powershell
resoloop init .
resoloop skills sync --check
# 更新が必要で、利用者編集との競合がないことを確認後
resoloop skills sync --update
~~~

`resoloop init`はskill内容と配布hashを`.agents/skills/.resoloop-bundled.json`へ記録します。`skills sync --check`はread-onlyで差分を検査し、`--update`は現在内容が前回配布hashと一致する未編集skillだけを更新します。利用者編集またはlockのない未知内容は`SKILL_SYNC_CONFLICT`で全更新前に停止します。Codexはcurrent directoryからrepository rootまでの `.agents/skills/` を読み込むため、このskillsは対象project内でだけ利用されます。CLI commandはprimitive、Skillはworkflowです。

同梱スキルはreferencesもfile単位でhash追跡します。lock schema 2の`files`へ移行し、schema 1の`skills`も読み込めます。referenceを利用者が編集した場合も全件preflightで保護し、欠損fileは復旧します。

## Plugins

プラグインは、1つのprojectにコマンド、スキル、UIXレシピ、toolsの検査を追加するパッケージです。プラグインに対応したResoLoopでは、`resoloop help`に`plugin install`の行があります。行が無い場合は、sourceからbuildしてください。

| 機能 | コマンド |
|---|---|
| 導入・一覧・削除 | `plugin install SOURCE [--ref GIT_REF]`、`plugin list`、`plugin remove NAME --yes`（`data/` も削除） |
| プラグインのコマンド | `resoloop [--project DIR] COMMAND [ARGUMENTS...]`（コマンド名より後ろの引数はプラグインへそのまま渡す） |
| スキルの配布 | `init`、`skills sync` が `.agents/skills/<skill>/` へコピー（結果はテキスト出力に出ないため、`--json` の `plugins` を見る） |
| UIXレシピ | `uix recipe list/describe/export`、宣言の `$recipe` が `PLUGIN:RECIPE` を受け付ける |
| toolsの検査 | `doctor --project DIR` が指定先の接続設定を使い、プラグインの検査結果を `plugin:<plugin-name>:<tool-name>` の項目で報告 |

詳しくは[プラグインのガイド](https://github.com/orange3134/resoloop/blob/main/docs/PLUGINS.ja.md)と[最小の例](https://github.com/orange3134/resoloop/tree/main/examples/plugins/hello)を参照してください。

## Tests

~~~powershell
dotnet test tests/RLoop.Tests/RLoop.Tests.csproj

$env:RESOLOOP_RUN_INTEGRATION="1"
$env:RESONITE_LINK_URL="ws://localhost:12449"
dotnet test tests/RLoop.IntegrationTests/RLoop.IntegrationTests.csproj --filter Category=Integration
~~~

Integration testは一意なResoLoop_Test_Integration_* Slotだけを作り、finallyでcleanupします。既存ユーザーコンテンツは操作しません。

## Logs and troubleshooting

resoloop logsはResonite内部の非公開APIへ依存せず、設定されたファイルまたはdirectoryの最新.logをtailします。

~~~powershell
$env:RESONITE_LOG_PATH="C:\path\to\Resonite\Logs"
resoloop logs --tail 200 --json
~~~

- CONNECTION_FAILED: ResoniteLinkがworldで有効か、画面上のportとURLが同じか確認
- COMPONENT_TYPE_NOT_FOUND: type searchの完全な結果を使う
- open generic: `resoloop type specialize '[FrooxEngine]FrooxEngine.DynamicValueVariable<>' string` でclosed genericを生成する
- COMPONENT_MEMBER_NOT_FOUND: type describeでflattened memberを確認
- VALUE_CONVERSION_FAILED: vector/quaternion/colorはJSON array/objectを優先し、エラーのtarget typeと受理例を確認
- FLUX_SDK_NOT_FOUND: flux-sdkをglobal toolとして導入、またはRESOLOOP_FLUX_EXECUTABLEを設定
- Flux type error: RESONITE_MANAGED_DATA_PATHまたは --library-path を確認

## In-game screenshots

`capture FILE.json --camera BOOKMARK --output capture.jpg` はブックマークのworld座標・注視点・縦画角と解像度を使って撮影します。manifestを自動applyする操作ではないため、必要なコンテンツを先にapplyしてください。Reflectionで `InteractiveCamera.Capture()` を確認し、専用の `ResoLoop_Test_Capture_*` Slotにカメラを生成します。撮影後は失敗時もそのSlotだけを削除します。既存のカメラは変更しません。

~~~powershell
resoloop capture content/main.json --camera main --output artifacts/main.jpg --url ws://localhost:<current-port> --json
resoloop capture content/main.json --camera main --output artifacts/main.png --screenshots-dir 'C:\Users\YOUR_NAME\Pictures\Resonite' --width 1280 --height 720 --capture-timeout 60 --json
~~~

標準の読み取り先は、Resonite本体と同じWindowsのPictures既知フォルダ配下の `Resonite` です。OneDriveリダイレクトがプロセス間で食い違う場合は、OneDrive直下のローカライズされたPictures候補も調べ、既存写真が最も新しい `Resonite` フォルダを自動選択します。保存先が別PCや共有先にある場合だけ、その写真フォルダをローカルから読み取れる `--screenshots-dir` で指定してください。新規フォルダはResoniteの初回書き出しを待ちます。元の写真は残し、完成した画像だけを `--output` へコピーします。PNGがJPEGに変換される設定では `.jpg` を使うか、ResoniteのKeep Original Screenshot Formatを有効にしてください。形式・解像度が違う場合はエラーになります。

OneDriveなどで保存先が異なる環境は、環境変数 `RESOLOOP_SCREENSHOTS_DIR` または `.resoloop.json` / `%USERPROFILE%\.resoloop\config.json` の `screenshotsDirectory` に保存先を設定できます。優先順位はCLI → 環境変数 → project設定 → user設定です。[examples/capture.json](examples/capture.json)は原点付近を撮る最小例です。

同じ写真フォルダを使うresoloopの同時撮影は拒否します。撮影中は他のカメラや手動の写真撮影を避けてください。公開APIには撮影要求と保存ファイルを対応付けるIDがないため、撮影前後の新規ファイル差分で検出し、複数候補があれば `CAPTURE_AMBIGUOUS` を返します。画像が届かない場合は `CAPTURE_EXPORT_TIMEOUT`（exit 8）となります。対象ワールドが表示中か、レンダラーが動作しているか、保存先が正しいか確認してください。`--capture-timeout` は書き出し待ち時間、`--command-timeout` は接続・準備を含めた全体の上限です。

成功時は `screenshotAvailable: true`、`format: jpeg` または `png` を返します。併記する `.scene.json` はmanifest上の要約です。オフラインの比較には従来の `--output capture.svg` を使えます。

`ownership`には一時camera Slotの`parentId`／`slotId`／`slotName`と`cleanupCompleted`を返します。現在はRootへ作成し、exact ID・名前を確認してcleanupします。`scene summary`の`bounds.kind`は`geometry`／`partial`／`pivots`で根拠を区別し、ローカルmesh assetの頂点から外形を取得します。親transform適用後のrest AABBであり、動作中の掃引範囲や衝突形状ではありません。

Slotの`--position`／`--scale`／`--rotation`はJSON配列・objectと従来comma形式に対応し、有限値を要求します。例: `resoloop slot update VERIFIED_SLOT --position '[1,2,3]'`。inspectにはSlot自身の`members`とIDも含まれ、item auditはその所有root内のPosition／Rotation fieldなどを内部参照として扱います。

strict validationはadapterの書込み変換を実行し、Nullable enumを含む不正値をasset import前に検出します。nested SyncObjectは指定された子だけを再帰比較し、省略された既定値を差分にせず、宣言値のdriftは検出します。古いcheckpointにmanifestのidentityFieldsを足すだけでは識別根拠は追加されません。候補と所有範囲を確認して復旧してください。新規Blender exportはproviderを名前付きSlotへ分け、旧root配置には`--legacy-root-providers`を指定できます。

撮影の実機テストは `RESOLOOP_RUN_INTEGRATION=1` と `RESOLOOP_RUN_CAPTURE_INTEGRATION=1` の両方を設定して実行します。`RESONITE_LINK_URL` と必要に応じて `RESOLOOP_SCREENSHOTS_DIR` を指定し、`dotnet test tests/RLoop.IntegrationTests --filter FullyQualifiedName~CaptureIntegrationTests` を実行してください。専用Slotは削除されますが、ゲームが保存した写真は写真フォルダに残ります。

## Known limitations

- ResoniteLink 0.13.1自体がBetaで、breaking changeの可能性があります。
- applyはschema v1のJSONのみです。operationは非atomicでrollbackはできませんが、操作単位のcheckpointと再実行手順を返します。
- List更新は公開API上whole-member replacementです。`diff`は要素added/removedを表示してから一括更新します。SyncObject要素は子memberを含む構造値へ正規化して比較します。
- `capture --output capture.jpg` / `.png` は専用のInteractiveCameraでゲーム内画像を撮影し、ローカルの写真書き出しを読み取ります。Resoniteのレンダラーと写真保存先へのアクセスが必要です。`.svg` は引き続きオフライン投影で、`screenshotAvailable: false` です。
- logsはLink protocolからのstreamではなく、明示されたローカルlog fileのtailです。
- runtime probeは `safe: true` と `--probe --yes` の二重許可が必要です。public Reflectionに公開されたSyncMethodを呼ぶ `method` probeに加え、fieldを一時変更してafter assertionをpollし、`finally`で元の値へ戻して復元確認する `set-member` probeを利用できます。公開されないinteractionはstructural-onlyで、test結果の`verification`は`partial`になります。`partial`を実機interaction確認済みとして扱わないでください。
- ResoniteLink 0.13.1はUIXの`SyncDelegate` memberをComponent definition/update modelへ公開せず、Dynamic Impulse helperと`CallInput.Trigger`も呼び出し可能なSyncMethodとして公開しません。resoloopはraw messageやmember名を推測せず、これらのinteractionをstructural-onlyとして報告します。
- Flux-SDK 1.9.xのinterface型global input（実機で確認した `IButton global` など）はdeploy前に`FLUX_INTERFACE_GLOBAL_UNSUPPORTED`で拒否します。concrete Componentの`element` inputからmodule内でglobal化するか、Dynamic Impulse bridgeを使用してください。`Slot element` inputの配線は正常動作を確認しています。

## Related measurements

- [UIX agent efficiency](docs/AGENT-EFFICIENCY.md) — implementation and measured before/after token usage
- [Control recipe efficiency](docs/CONTROL-RECIPE-EFFICIENCY.md) — expanded controls and a separate before/after benchmark
- [Authoring assistance efficiency](docs/AUTHORING-EFFICIENCY.md) — two runs per version measuring declaration, material-reference and capture assistance
- [Batched observation and direct recipes](docs/OBSERVATION-RECIPE-EFFICIENCY.md) — follow-up implementation, fixed-operation replay and independent authoring comparison

## License and upstream notes

ResoniteLinkはMIT、Flux-SDK programmatic integrationはAGPL-3.0-or-laterです。この構成はFlux-SDKへリンクするため、resoloopの配布条件もAGPL-3.0-or-laterとしています。公開インターフェースを中心に実装し、非公開Resoniteソースやデコンパイル結果を同梱していません。
