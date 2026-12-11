# MC2CheckerGui 設計仕様書（段階実装・UIフレームワーク非依存版）

対象: WPF 版 `MC2CheckerGui`（net11.0-windows）。Avalonia UI / WinUI 3 への移植用。
方針:
- **§1 → §2 → §3 → §4 → §5 の順に上から実装することで、各ステップ単体でビルド・検証が完結する依存順**に再構成している。
- 元の設計仕様書および本日追加した「コネクション」タブ関連機能の**全仕様・全計算式・全正規表現・全定数を一切省略・圧縮せずそのまま保持**している。
- コードで確認できた事実のみ記載。確認できない項目・未実装は「**【未実装/未確認】**」と明記する。

---

## 目次
- **§1. プロジェクト基盤・データモデル・永続化・ローカライズ**
- **§2. 外部プロセス制御（mihomo）・購読取得・ルーターAPI連携**
- **§3. 計測エンジン・ネットワーク通信ロジック**
- **§4. メインウィンドウ・スピードテスト画面・結果ペイン**
- **§5. 「コネクション」タブ・設定/IPフィルタダイアログ・全体結合**
- **§6. 現時点での未実装・仮実装（TODO）リスト**
- **付録A. 計測モード一覧**
- **付録B. 定数・正規表現一覧**

---

## §1. プロジェクト基盤・データモデル・永続化・ローカライズ

**この章のゴール**: UI フレームワークに依存しないモデル層・設定保存・日別ログ・多言語管理・ユーティリティを実装し、最初にコンパイルが通る土台を作る。

### 1.1 目的とアプリ概要
Clash/Mihomo 形式のプロキシ購読（サブスクリプション）のノードを、ローカルで起動した **mihomo コア**経由で一括計測するツール。
計測項目: Ping(204)、YouTube/Gemini/Antigravity の地域・解禁判定、Google/GitHub/Cloudflare/YouTube/Twitter(X)/Telegram/任意URL のダウンロード速度。
補助機能: ルーター(Mihomo External Controller)のプロキシグループ操作、リアルタイム接続（Connections）監視・フィルタ・列カスタマイズ・切断、結果タブの保存/読込、多言語(ja/en/zh)。

### 1.2 非機能・ポータブル・例外要件
- **ポータブル構成**: 設定・キャッシュ・ログ・ツールはすべて**実行ファイルのディレクトリ基準**（レジストリ不使用）。発行は自己完結(SelfContained)・win-x64・単一ファイル圧縮・ReadyToRun。
- **外部バイナリ依存**:
  | 依存 | 内容 |
  |---|---|
  | `tools\mihomo.exe` | MetaCubeX/mihomo (windows-amd64)。無ければ初回ロード時に GitHub Releases から自動DL（§2.1）。**プロキシプロトコル処理・ローカルプロキシ・API はすべて mihomo が担当** |
  | Microsoft Edge WebView2 Runtime | YouTube Cookie 取得（§3.6）のみ使用。無い場合は Cookie 自動取得不可 |
  | インターネット接続 | GitHub API、各テスト先、ルーター External Controller API |
- **NuGet パッケージ（元実装）**:
  | パッケージ | 版 | 用途 | 移植時の扱い |
  |---|---|---|---|
  | Emoji.Wpf | 0.3.4 | ログ・グループ名・コネクション列（`Chains`, `Outbound`）のカラー絵文字描画 | WPF固有。移植先は標準のカラー絵文字描画で代替 |
  | Microsoft.Web.WebView2 | 1.0.4370.26 | YouTube ログイン/Cookie取得 | Avalonia は代替（WebView 系パッケージ）要検討。**新規外部パッケージ追加なので要確認** |
  | WTelegramClient | 4.4.13 | Telegram MTProto クライアント | UI非依存。そのまま使用可 |
  | YoutubeExplode | 6.6.4 | YouTube ストリームURL解決・ダウンロード | UI非依存。そのまま使用可 |
- **Win32 P/Invoke**: `shlwapi!StrCmpLogicalW`（自然順ソート）、`dwmapi`（ダーク化）。他OSでは自然順比較を自前実装する。
- **未処理例外**: UIスレッド例外は握りつぶしてエラーダイアログ表示、AppDomain 例外は `[HH:mm:ss] [FATAL] {ex}` を同期でログファイルへ追記。
- **終了時**: ログ書込キューを最大2秒待ってフラッシュ。

### 1.3 ファイル配置（すべて実行ファイルディレクトリ基準）
| パス | 形式 | 内容 |
|---|---|---|
| `settings.json` | JSON(インデント, UTF-8 BOMなし) | `AppSettings` |
| `tabs_session.json` | JSON(コンパクト) | `TabsSessionData` |
| `yaml\sub_{hex}.yaml` | YAML生データ | 購読キャッシュ。`hex = SHA256(UTF8(url.Trim()))` の先頭8バイトを小文字hex |
| `logs\yyyy-MM-dd.log` | テキスト | 日別ログ |
| `tools\mihomo.exe` | バイナリ | mihomo本体 |
| `tools\tools_meta.json` | JSON | `{ "Mihomo": { "Version": tag, "ReleaseDate": 日時 } }` |
| `tools\tg_config.json` | JSON | `{ "ApiId","ApiHash","Phone" }` |
| `tools\tg_session.dat` | WTelegram セッション | Telegramログイン状態 |
| `tools\youtube_cookies.txt` | Netscape cookies | YouTube Cookie |
| `tools\bak\youtube_cookies.txt` | 同上 | バックアップ（保存の度に上書き、世代なし） |
| `tools\yt_webview_profile\` | WebView2ユーザーデータ | ログイン保持 |
| `tools\runtime_cache\` | 実行時 | mihomo作業ディレクトリ（`config.yaml`, `sub_nodes.yaml`）。mihomo.exeの隣の `runtime_cache` |
| 結果JSON | ユーザー指定 | `SavedResultFile`（既定名 `mc2checker_yyyy-MM-dd.json`） |

JSONは大文字小文字を区別しない読込（Source Generator `AppJsonContext` 推奨）。読込失敗(例外)は握りつぶして null、保存失敗も握りつぶし（**エラー通知なし**）。

### 1.4 `AppSettings`（settings.json）
| キー | 型 | 既定値 | 説明 |
|---|---|---|---|
| Profiles | List<SubscriptionProfile>? | null | プロファイル一覧 |
| ActiveProfileId | string? | null | |
| SubUrlHistory | List<string>? | null | 旧版移行用。読込時 `Profile N` 名で取込 |
| MihomoPath | string? | null | UIから編集不可。DL時に自動保存 |
| RouterApiUrl | string? | null(UI既定 `http://192.168.50.1:9990`) | |
| RouterSecret | string? | null | 平文保存 |
| RouterGroupNames | List<string>? | null | 表示グループ順序 |
| Language | string | `"ja"` | ja/en/zh |
| WindowWidth / WindowHeight | double | 0 | |
| WindowLeft / WindowTop | double? | null | |
| IsMaximized | bool | false | 最大化時は RestoreBounds を保存 |
| LeftPaneWidth / RightPaneWidth / TopSubWidth / TopStartWidth | double | 0 | |
| MiddlePaneHeight / BottomPaneHeight / LogPaneHeight | double | 0 | |
| SelectedTestModeTag | string | `"PING_204"` | |
| CustomTargetUrl | string | `""` | |
| NodeFilterText | string | `""` | |
| NodeExcludeText | string | `"×2 ipv6"` | |
| ResultFilterText / ResultExcludeText | string | `""` | 左ペインのみ保存 |
| ResultColumnWidths | Dictionary<int,double> | {} | 列インデックス1〜14のうち可視で幅>0のもの（左ペインのみ）。復元は幅>=30。**詳細(最終列)は対象外** |
| UiUpdateIntervalMs | int | 500 | |
| MeasureTimeoutMs | int | 5000 | |
| YellowThresholdMs | int | 400 | |
| RedThresholdMs | int | 800 | |
| ParallelConcurrency | int | 12 | |
| MeasureIpMode | string | `"IPV4"` | IPV4/IPV6/DUAL |
| ShowSelectedNodesOnly / ShowIpv4BadgeOnly / ShowIpv6BadgeOnly | bool | false | |
| ConnectionVisibleColumns | List<string>? | null（既定9列） | コネクションタブの表示列キー順序（§5.2）。null または空時は `["Host", "Close", "RuleDest", "Chains", "DlSpeed", "UlSpeed", "DlTotal", "UlTotal", "Duration"]` |

読込時補正: `timeout<500→5000`、`yellow<=0→400`、`red<=yellow→max(800, yellow+100)`、`concurrency` は 1〜48 にクランプ。

### 1.5 `SubscriptionProfile`
| プロパティ | 型 | 既定 | 永続化 |
|---|---|---|---|
| Id | string | GUID(N)先頭12桁 | ○ |
| Url | string | "" | ○ |
| SelectedNodes | List<string>? | null(=全選択) | ○ |
| Name | string | "Profile" | ○ |
| UploadBytes / DownloadBytes / TotalBytes | long | 0 | ○ |
| ExpireUnix | long | 0 | ○ |
| LastUpdated | DateTime? | null | ○ |
| IsSelected, IsUpdating | bool | false | ✕ UI専用 |
| TrafficText, UsagePercent, ExpireText, LastUpdatedText | 計算 | | ✕ |

### 1.6 メモリ上のモデル・ファイルモデル
**`MeasureResult`**（JSON永続対象、コンストラクタ引数=プロパティ）:
| プロパティ | 型 | 既定 | JSON |
|---|---|---|---|
| Index | int | - | ○ 測定対象ノードの連番 |
| SubOrder | int | 0 | ○ 0=親行、1,2…=サブ行（Twitter の画像/動画行） |
| Node | string | - | ○ |
| Status | string | - | ○ `OK/CN/NG/DEAD/-`/測定中/待機中 |
| RegionCode | string | - | ○ |
| Ipv4 / Ipv6 | string | `"-"` | ○ |
| Ipv4Host / Ipv6Host | string | `"-"` | ○ |
| Ipv4LatencyMs / Ipv6LatencyMs | double? | null | ○ |
| AvgSpeed / PeakSpeed | double? | null | ○ (MB/s) |
| TotalMb | double? | null | ○ |
| StartupSec | double? | null | ○ |
| Detail | string | - | ○ |
| TrafficMultiplierOverride | double? | null | ○ |
| IsSelected | bool | true | ✕ |
| IsPrimaryRow | bool | `SubOrder==0` | ✕ |
| IndexText | string | SubOrder==0 なら Index | ✕ |
| TrafficMultiplier | double | `Override ?? GetTrafficMultiplier(Node)` | ✕ |
| BilledTotalMb | double? | `TotalMb×TrafficMultiplier` | ✕ |
| StatusKind / IsCancelledRow / TotalMbDisplay | 計算 | | ✕ |
全プロパティは変更通知付き（ObservableObject）。測定中にリアルタイム更新される。

**`ConnectionsResponse` / `ConnectionItem` / `ConnectionMetadata`**（Mihomo `/connections` JSON デシリアライズ用、`AppJsonContext` 登録対象）:
- `ConnectionsResponse`: `DownloadTotal(long)`, `UploadTotal(long)`, `Memory(long)`, `Connections(List<ConnectionItem>)`。
- `ConnectionMetadata`: `Network`, `Type`, `SourceIP`, `DestinationIP`, `SourcePort`, `DestinationPort`, `Host`, `ProcessPath`（すべて `string`）。
- `ConnectionItem`（`INotifyPropertyChanged` 実装、キャッシュ済み表示プロパティ保持）:
  - JSONプロパティ: `Id(string)`, `Metadata(ConnectionMetadata)`, `Upload(long)`, `Download(long)`, `Start(DateTimeOffset)`, `Chains(List<string>)`, `Rule(string)`, `RulePayload(string)`。
  - キャッシュ表示プロパティ:
    - `HostDisplay`: `Metadata.Host`（空の場合は `Metadata.DestinationIP`）。IPv6（`:` を含み `[` で始まらない）は `[host]` に括り、`DestinationPort` があれば `:{DestinationPort}` を付与。
    - `RuleDisplay`: `RulePayload` ありなら `"{Rule} ({RulePayload})"`、なしなら `Rule`。
    - `ChainsDisplay`: `Chains` 配列を逆順にし `" ◎ "` で連結表示。
    - `OutboundNodeDisplay`: `Chains.Count > 0 ? Chains[0] : ""`。
    - `SourceIpOnly`: `string.IsNullOrWhiteSpace(Metadata.SourceIP) ? "Inner" : Metadata.SourceIP`（ルーター内部通信を `"Inner"` 表記）。
    - `SourceDisplay`: `Metadata.SourcePort` ありなら `"{SourceIpOnly}:{Metadata.SourcePort}"`、なしなら `SourceIpOnly`。
    - `NetworkTypeDisplay`: `Metadata.Type` ありなら `"{Metadata.Network.ToUpperInvariant()} / {Metadata.Type}"`、なしなら `Metadata.Network.ToUpperInvariant()`。
    - `TypeOnlyDisplay`: `Metadata.Type`。
    - `ProcessDisplay`: `string.IsNullOrWhiteSpace(Metadata.ProcessPath) ? "" : Path.GetFileName(Metadata.ProcessPath)`。
    - `RuleNameOnly`: `Rule`。
    - `SourcePortOnly`: `Metadata.SourcePort`、`SniffHostOnly`: `Metadata.Host`、`DestinationIpOnly`: `Metadata.DestinationIP`、`DestinationPortOnly`: `Metadata.DestinationPort`。
    - `SourcePortNum` / `DestPortNum`: 数値ソート用整数（パース不可時は `0`）。
    - `DownloadSpeedText` / `UploadSpeedText`: `B/s` / `KB/s` / `MB/s` / `GB/s`（0以下は `"0 B/s"`）。
    - `DownloadTotalText` / `UploadTotalText`: `B` / `KB` / `MB` / `GB` / `TB`。
    - `DurationText`: `>=1h`→`"{(int)TotalHours}h {Minutes}m"`、`>=1m`→`"{Minutes}m {Seconds}s"`、他→`"{Math.Max(0, (int)TotalSeconds)}s"`。
    - `SearchTarget`: 全テキスト列（`HostDisplay`, `RuleDisplay`, `ChainsDisplay`, `DownloadSpeedText`, `UploadSpeedText`, `DownloadTotalText`, `UploadTotalText`, `DurationText`, `NetworkTypeDisplay`, `Metadata.Type`, `ProcessDisplay`, `Metadata.ProcessPath`, `Rule`, `OutboundNodeDisplay`, `SourceDisplay`, `Metadata.Host`, `Metadata.DestinationIP`, `Metadata.DestinationPort`）をスペース連結した検索用キャッシュ文字列。
    - `DownloadSpeedBps` / `UploadSpeedBps` / `IsActive`。
  - `InitializeStaticDisplay(downSpeed, upSpeed, now)`: ワーカースレッド上で初回文字列と `SearchTarget` を一括構築。
  - `ApplyLiveUpdate(download, upload, downSpeed, upSpeed, isActive, now, notifyUi)`: 表示文字列（`DownloadTotalText`, `UploadTotalText`, `DownloadSpeedText`, `UploadSpeedText`, `DurationText`）が実際に変化し、かつ画面表示中（`notifyUi == true`）の項目のみ `PropertyChanged` を発火し、`SearchTarget` を再構築する。

**`NodeItem`**: Index(int,不変), Name(string,不変), IsSelected, HasIpv4, HasIpv6。
**`RouterProxyGroupItem`**: GroupName, DisplayIcon, DisplayTitle（先頭の絵文字/記号1要素を分離: サロゲートペア or U+2190–2BFF）, GroupType, AllNodes(List<string>), CurrentNode, IsSelectable(AllNodes>0 ∧ type∈Selector/URLTest/Fallback/LoadBalance)。
**`LogLineItem`**: BaseText(不変), Text(可変)。
**`ResultTabItem`**: Id(12桁), Title, TestModeTag, TargetUrl, Summary, FilterText, ExcludeText, SpeedFilterKey(`AVG_SPEED`), SpeedFilterMin, LatencyFilterKey(`IPV4_LATENCY`), LatencyFilterMax, PaneIndex(0左/1右), CreatedAt, IsDefaultEmpty, IsSaved, Results(ObservableCollection<MeasureResult>)。
**`TwitterTierMetric`**: Ok, AvgMbs, PeakMbs, TotalMb, TtfbMs?, IpVersion, IpAddress, Detail, Host="-", Ipv4="-", Ipv6="-"。
**`TelegramConfig`**: ApiId, ApiHash, Phone。**`ToolMetadata`**: Version?, ReleaseDate?。**`ProxySwitchPayload`**: `name`。

**結果ファイル `SavedResultFile`**:
```json
{ "Format": "MC2CheckerResult", "Version": 1, "Title": "...", "TestModeTag": "...", "TargetUrl": "...",
  "Summary": "...", "SavedAt": "日時", "Results": [ MeasureResult... ] }
```
- 保存: インデント付き、UTF-8 BOMなし。
- 読込検証: ルートがオブジェクト／`Format` が文字列 `MC2CheckerResult`／`Results` が配列／`Version>=1`／各要素の `Node`,`Status` が非null。いずれか不成立は読込失敗。
- 読込: 複数選択可。新規タブに追加（空の既定タブが1つあれば再利用）、`IsSaved=true`、`CreatedAt=SavedAt`、タイトル空ならファイル名。

**セッション `TabsSessionData`（tabs_session.json）**:
`{ ActiveTabId, RightActiveTabId, IsSplitView, Tabs: [SavedTabState] }`。`SavedTabState` = `ResultTabItem` の永続項目（Id, Title, TestModeTag, TargetUrl, Summary, フィルタ6項目, PaneIndex, CreatedAt, IsDefaultEmpty, IsSaved, Results）。終了時およびタブ操作・測定完了毎に保存。復元: `PaneIndex==1`→右。左が空なら空タブ追加。`IsSplitView` または右タブがあれば分割復元。

### 1.7 ログファイル管理（`LogFileService`）
- `logs\yyyy-MM-dd.log`（日別＝ローテーション単位）、UTF-8 BOMなし。保持30日（起動時、名前が日付形式で30日より古い `*.log` を削除）。
- 起動時、新しい日から逆順に最大3000行（空行除外）を読み、時系列順にUIログ先頭へ挿入。
- 書込: 無制限チャネル＋専用ワーカーが1行ごとに `AppendAllText`（バッチ化なし、実質即時）。進行中行の更新はファイル最終行の置換（末尾から8KBチャンクで最終行頭を探し切詰め再書込）。クリア時は全 `logs\*.log` を削除。例外はすべて握りつぶし。

### 1.8 多言語管理（`LocalizationService`）
- **言語別キー定義ファイル**: 全翻訳キーおよび日・英・中の文言・プレースホルダー（`{0}`, `{1}` 等）の完全な定義は、別ファイル **`localization_keys.md`** を参照すること。
- **言語切替・API仕様**: `ja` / `en` / `zh` の 3 言語をサポートし、`Get(key)` および `Format(key, args)` を提供する。言語切替時は内部キャッシュと UI バインディングを即時更新し、`settings.json` の `Language` に保存する。
- **移植時の汎用化設計**: UI フレームワーク固有の `ResourceDictionary` 差し替えに依存せず、`INotifyPropertyChanged`（インデクサ `this[key]`）または `LanguageChanged` イベント経由で各 UI フレームワークへバインドする構造が推奨される。
- **固定ログ文言**: 一部の診断ログ（`[Cookie] …`、`[事前解析] …`、`DL時間：` 等）はローカライズ対象外で日本語固定となっている。

---

## §2. 外部プロセス制御（mihomo）・購読取得・ルーターAPI連携

**この章のゴール**: `mihomo.exe` のダウンロード・起動・ノード切替、サブスクリプション YAML の取得・キャッシュ、ルーター REST API（グループ切替・接続監視/切断）を実装する。

### 2.1 mihomo 自動取得・更新 (`ToolDownloadService`)
- 最新取得: `GET https://api.github.com/repos/MetaCubeX/mihomo/releases/latest`（UA `MC2CheckerGui/1.0`、タイムアウト12秒、認証なし）。使用フィールド: `tag_name`, `published_at`, `assets[].name`, `assets[].browser_download_url`。
- アセット選択: 名前に `windows` と `amd64` を含み、`compatible` を含まず、`.zip` で終わる最初の1件。無ければ例外「asset not found」。
- DL: タイムアウト3分、`ResponseHeadersRead`、64KiBバッファで `tools\{AssetName}` へ保存 → `tools\_mihomo_extract` へ展開(上書き) → 配下を再帰検索し**最初の `*.exe`** を `tools\mihomo.exe` へ上書きコピー → 更新日時を `published_at` に設定 → `tools_meta.json` 保存 → 展開フォルダとZIP削除。**ハッシュ/署名検証なし。**
- 進捗: UI更新間隔毎に（現在速度, 総MB, 経過秒）を通知。総サイズ不明のため%表示なし。表示 `{≥1MB/s: F2 MB/s, 未満: F1 KB/s} ({mb:F1} MB / {elapsed:F1}s)`。
- パス解決: 設定値(環境変数展開)→exe相対→`tools\mihomo.exe`→null。
- 新版判定: ローカルexeなし/最新不明→false。メタの Version があれば先頭 `v/V` を除いた文字列が**不一致なら新版**（大小比較ではない）。Versionなしなら `published_at > exeの更新日時+5分`。
- UI: 起動時に自動確認（失敗は無視）。更新ボタン: 実行中mihomo停止→DL→（アクティブプロファイルあれば）再ロード。DL中は停止ボタン有効。

### 2.2 ローカルプロキシ制御（`LocalMihomoService` / mihomo 組み込み方式）
**方式**: 外部プロセス `mihomo.exe` を起動し、全測定トラフィックは**ローカルの HTTP/SOCKS 混在(mixed)ポート**経由で流す。ノード切替は mihomo の REST API で行う。

起動手順 (`StartAndFetchNodesAsync`):
1. 既存インスタンスを停止。**同一実行パスの**既存 mihomo プロセスのみ Kill（他の Clash Verge 等は終了させない）。50ms待機。
2. セッションシークレット = `Guid.NewGuid().ToString("N")`。作業dir = `{mihomo.exeのdir}\runtime_cache`。
3. `sub_nodes.yaml`（購読バイト列そのまま）と `config.yaml` を書込（UTF-8 BOMなし）。
4. `mihomo.exe -d "{workDir}" -f "{configFile}"`（非表示、stdout/stderr を直近20行のキューに保持）。
5. `GET http://127.0.0.1:19090/proxies/TEST_GROUP` を50ms間隔でポーリング（Bearer認証、1リクエスト5秒/接続3秒）。成功したら `all[]` を返す。プロセス早期終了なら例外（終了コード＋直近ログ）、全体タイムアウト(10秒)で `TimeoutException`（最後のエラー＋mihomoログ付き）。失敗時は mihomo 停止。

**生成 config.yaml**（`MeasureIpMode` が `IPV6`/`DUAL` なら `enableIpv6=true`、`ip-version` は `dual`、他は `ipv4`）:
```yaml
mixed-port: 17890
allow-lan: false
bind-address: 127.0.0.1
mode: rule
log-level: silent
ipv6: {true|false}
dns:
  enable: true
  enhanced-mode: redir-host
  ipv6: {true|false}
  nameserver:
    - [https://1.1.1.1/dns-query](https://1.1.1.1/dns-query)
    - [https://dns.google/dns-query](https://dns.google/dns-query)
external-controller: 127.0.0.1:19090
secret: "{セッションシークレット}"
listeners:            # w = 0..47 (48本)
  - name: in_{w}
    type: mixed
    port: {17890 + 1 + w}
    listen: 127.0.0.1
proxy-providers:
  sub:
    type: file
    path: ./sub_nodes.yaml
    override:
      ip-version: {dual|ipv4}
proxy-groups:
  - name: "TEST_GROUP"          # type: select, use: [sub]
  - name: "TEST_GROUP_{w}"      # w = 0..47, type: select, use: [sub]
rules:
  - IN-NAME,in_{w},TEST_GROUP_{w}   # w = 0..47
  - MATCH,TEST_GROUP
```
**ルーティングの意味**:
- 17890 (`TEST_GROUP`): 直列計測用（速度系）。ノード切替は `PUT /proxies/TEST_GROUP`。
- 17891〜17938 (`in_{w}` → `TEST_GROUP_{w}`): 並列計測用の**ワーカー専用ポート**。スロット w は固有のセレクタグループに紐づくため、ノードを同時に別々に切替えられる。
- API: `http://127.0.0.1:19090`、`Authorization: Bearer {secret}`。

**ノード切替** `SwitchNodeAsync`: `PUT /proxies/{Uri.EscapeDataString(group)}` Body `{"name":"<node>"}` → 成功(2xx)なら true。切替後に 30〜50ms 待機してから計測開始。

**計測用 HttpClient** `CreateProxyHttpClient(timeoutSec, port=17890)`:
- Proxy=`http://127.0.0.1:{port}`、リダイレクト最大8、接続タイムアウト3秒、`PooledConnectionLifetime=0`（接続再利用しない）、`Connection: close`、自動解凍(GZip/Deflate/Brotli)。
- `User-Agent: Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36`、`Accept-Language: en-US,en;q=0.9`。
- `Timeout = timeoutSec`。

**Telegram のみ別方式**: HTTPではなく生TCPで `127.0.0.1:17890` に接続し、**SOCKS5** を試し、失敗時は **HTTP CONNECT** にフォールバック（§3.4.5）。

### 2.3 サブスクリプション取得・YAML処理（`SubscriptionService`）
**重要な前提**:
**アプリ本体はYAMLをパースせず、プロトコル個別のパラメータ解析も実装していない。** 購読YAML(Clash形式)は**そのまま mihomo の proxy-provider(file) に渡し**、ノード名一覧は mihomo の REST API から取得する。したがってプロトコル（Shadowsocks, VMess, VLESS, Trojan, Hysteria2, TUIC, WireGuard 等）の必須/任意パラメータ検証・不正ノードスキップは **mihomo が行う（アプリ側コードには存在しない）**。
**【未実装/未確認】** 独自YAMLパーサー、`vmess://` 等のURIスキームパーサー、Base64購読の復号は存在しない。移植版が mihomo を使い続けるなら新規実装不要。

**購読ダウンロード (`DownloadSubscriptionAsync`)**:
- `GET {url}`、`User-Agent: clash-verge/v1.7.7`、プロキシ不使用、リダイレクト追従、自動解凍(全方式)、接続タイムアウト10秒・全体25秒。`EnsureSuccessStatusCode`（非2xxは例外）。
- 本文(byte[])をそのまま保持。
- ヘッダ `subscription-userinfo` を正規表現 `(upload|download|total|expire)\s*=\s*(\d+)`（大小無視）で解析 → UploadBytes/DownloadBytes/TotalBytes/ExpireUnix。
- プロファイル名の決定順:
  1. ヘッダ `profile-title`（`base64:` 接頭辞なら Base64→UTF-8復号、失敗時は無視して次へ）
  2. `Content-Disposition` の `filename*=UTF-8''...`（RFC5987）→ `filename=...`。URLデコードし拡張子を除去。
  3. 本文先頭4096バイトの `proxy-groups:` 以降の最初の `- name:` の値（引用符除去）
  4. 取得できなければ null（既存名を維持）
- 成功時: YAMLを `yaml\sub_{hex}.yaml` にキャッシュ、プロファイルの使用量・名前・LastUpdated を更新、保存。
- 失敗時: ステータス「読込エラー」＋ログ＋エラーダイアログ（アクティブ化時は mihomo 停止）。

**ノード一覧の取得と除外**:
1. `mihomo.StartAndFetchNodesAsync(path, yamlBytes, 10秒)` → `GET /proxies/TEST_GROUP` の `all[]` の文字列をそのまま候補とする（§2.2）。
2. **情報ノード除外**（正規表現、大小無視）: `剩余流量|距离下次|套餐到期|二倍计费|正常计费区|不显示节点|官网|重置|到期|余额|公告|通知|网址|群组|👇|👆|👉|👈|✈️|✈|📢|⚠|🔥|💡|❗|❓|📌|-{5,}|bgp\.bet`。
3. ログに「候補数-除外数」と除外数を出力。

### 2.4 ルーターAPI連携（`RouterApiService`）
共通: 共有 `HttpClient`（`UseProxy = false`）、HTTP タイムアウト5秒（接続3秒）。Secret が空でなければ `Authorization: Bearer {secret}`。

- **グループ取得** `GET {base}/proxies`: `proxies` 内で `type ∈ {Selector, URLTest, Fallback, LoadBalance}` のみ採用。取得: `type`, `now`, `all[]`。`all` からは情報ノード正規表現(§2.3)に一致するもの・空文字を除外。DIRECT/REJECT/GLOBAL は除外。
- **既定表示グループ**: `["手动切换","YouTube","Google","AI","GitHub","Chat","Twitter(X)"]`。ユーザー定義(`RouterGroupNames`)があればそれを優先。順に `IsGroupMatch` で最初に一致したものを重複なく採用。
- `IsGroupMatch(name,target)`: 大文字小文字無視で完全一致、または `name` が `" "+target` で終わる（`📹 YouTube` ⇔ `YouTube`）。
- **ノード切替** `PUT {base}/proxies/{Uri.EscapeDataString(group)}` Body `{"name":"<node>"}`（`application/json`）。
- **割当** `AssignNodeAsync`: `GET /proxies/{group}`（401/404は即返却）→ `all` から最適ノード解決（①完全一致 ②末尾の ` [..]` 接尾辞除去して一致 ③`raw+" "` 前方一致/`" "+raw` 後方一致の最短 ④部分一致の最短 ⑤raw）→ PUT。401/400はエラー結果を返す。成功時、グループが「手动切换」なら、`总模式` グループの現在値が当該グループでなければ PUT で切替（失敗は無視）。
  - UI側エラー: 行未選択、URL空、401(認証)、404(グループなし)、400(ノードなし。グループ内ノード先頭5件を例示)、その他は接続エラーダイアログ。サブ行選択時は同Indexの親行のノード名を使用。
- **接続切断** `CloseGroupConnectionsAsync`: `GET /connections` の `connections[]` のうち `chains[]` のいずれかがグループ名と `IsGroupMatch`（双方向）、または（グループが「手动切换」の時）`总模式` に一致するものの `id` を収集し、並列度8で `DELETE /connections/{id}`。成功件数>0 ならステータスに追記。
- **テスト用退避**: 測定開始時、ルーターURLが設定されていれば、グループ名 **`漏网之鱼`** の現在ノードを取得し DIRECT でなければ PUT で `DIRECT` に切替（80ms待機）。測定終了(finally)で元のノードへ復元（`RestoreGroupNodeAsync`、元が空/DIRECTなら何もしない）。切替失敗は警告ログのみで続行。
- **Mihomo Connections API（コネクションタブ用）**:
  - `GET {baseUrl}/connections`: アクティブ接続一覧（`connections[]`）、全体累計転送量（`downloadTotal`, `uploadTotal`）、メモリ使用量（`memory`）を `ConnectionsResponse` として取得する。
  - `DELETE {baseUrl}/connections/{id}`: 指定 ID の接続を切断する（`Uri.EscapeDataString(id)`）。
  - `DELETE {baseUrl}/connections`: すべてのアクティブ接続を一括切断する。

---

## §3. 計測エンジン・ネットワーク通信ロジック

**この章のゴール**: 判定系4モード（並列）および速度系7モード（直列）の全計測ロジックと、YouTube Cookie・Telegram MTProto 処理を実装する。

### 3.1 共通制御・一時停止ゲート
- **`AsyncPauseGate`**: `Pause()` で未完了 `TaskCompletionSource` を作成、`Resume()` で完了、`WaitAsync(ct)` は完了済なら即 return、未完了なら待機（`ct` 対応）。各ノード処理の前に `await gate.WaitAsync(ct)`。Esc 押下時に `Pause`、ダイアログ後に必ず `Resume`。
- **測定中の行表示**: 速度系の測定中は1秒周期(`PeriodicTimer`)で `Detail` を `"{基本文言} ({経過秒}s)"` 形式に更新。ノードが完了(`nodeRunActive=0`)した後は更新しない。

### 3.2 Exit IP / 国コード / 実アクセス先IP
**(a) ノード出口国コード** `LookupNodeExitCountryAsync(client)`:
- 1リクエストのタイムアウト = `clamp(MeasureTimeoutMs, 1500, 3500)` ms。
- `GET http://1.1.1.1/cdn-cgi/trace`（IPV6は `http://[2606:4700:4700::1111]/cdn-cgi/trace`）。
- レスポンステキストの `loc=XX` 行を抽出。大文字化し、長さ2〜3・全てA-Z・`XX`/`T1`でない場合のみ有効、他は `"-"`。
- 順序: `IPV6`=v6のみ。`IPV4`=v4のみ。`DUAL`=v4→（`-`なら）v6。
- 失敗は `"-"`（例外は握りつぶす。ただしキャンセルは伝播）。
- 注: JSON APIは使用していない。出口IPアドレス自体は取得・表示しない。

**(b) 実アクセス先IPの解決（DoH, プロキシ経由）** `ResolveHostIpsViaProxyAsync(client, host, nodeName)`:
- host が `-`/空→`("-","-")`。`[v6]` 形式や `host:port` からホスト部のみ抽出。IPリテラルならそのまま返す。
- IPモード: `needV4 = mode != IPV6`、`needV6 = mode != IPV4`。
- キャッシュ: キー `"{nodeName}|{ipMode}|{host}"`、有効5分、最大2048件（超過で全クリア）。いずれかのIPが取得できたときだけ保存。
- 各レコードタイプのDoH（A=type 1 / AAAA=type 28）を並列実行。タイムアウト `clamp(MeasureTimeoutMs,1500,4000)` ms（エンドポイント毎）。
- エンドポイント順: `https://1.1.1.1/dns-query?name={host}&type={A|AAAA}` → `https://8.8.8.8/dns-query?...`。`Accept: application/dns-json`。非2xx/例外なら次へ。
- JSON `Answer[]` のうち `type==期待値` の `data` をIPパースし、型に合致する最初の1つを採用。なければ `"-"`。

**(c) 実際に接続したIPの検出** `DetectTestedIpInfoAsync(apiClient, apiPort, nodeName, ct, isDead, proxyClient, expectedHost)`:
1. `isDead` なら `("-","-","-")`。
2. `GET http://127.0.0.1:19090/connections` の `connections[]` を**末尾から**走査。`chains[]` のいずれかが `nodeName` と完全一致(Ordinal)する接続のみ対象。
3. `metadata.host`（IPリテラルなら空扱い）、`metadata.destinationIP` を取得。host/destIP が補助ホスト集合 `{api4.ipify.org, api6.ipify.org, api.ipify.org, ip-api.com, ipwho.is, 1.1.1.1, 8.8.8.8, 2606:4700:4700::1111}` に含まれる接続は除外。
4. `expectedHost` 指定時: host が一致しない接続は、まだ `foundHost` 未設定ならフォールバック候補として保持してスキップ。一致したら採用してbreak。`expectedHost` なしなら最初に host or destIP を持つ接続を採用。
5. `foundDestIp` が有効IPなら `(IPv4|IPv6, ip, host)` を返す。
6. 無ければ DoH解決（`proxyClient` 指定時）。優先: `IPV6`ならv6、次にv4、次にv6。
7. すべて失敗なら `(IPモードがIPV6ならIPv6、他IPv4, "-", host)`。

### 3.3 判定系モード（並列実行: Ping / YouTube Region / Gemini / Antigravity）
共通: タイムアウト = `max(500ms, MeasureTimeoutMs)`（リンクCTSで`CancelAfter`）。ユーザーキャンセルは伝播、その他例外は `DEAD`（詳細「接続タイムアウト」）。ダウンロード総量 `TotalMb = round(bytes/1048576, 2)`。

**(1) `PING_204`** (`CheckGstaticPingEndpointAsync`):
- URL既定 `http://www.gstatic.com/generate_204`（不正URLも既定に置換）。
1. DoHで host の v4/v6 を解決。
2. 各IP（IPモードで要求されたもののみ）へ HTTP GET: `http`スキームなら URL のホストをIPリテラルに置換（v6は`[]`）、`Host` ヘッダは元ホスト(+非既定ポート)。`ResponseHeadersRead`。成功条件=ステータス 200〜399。レイテンシ=`Stopwatch`でヘッダ受信までのms。通信量は固定 `0.001` MB。
3. 両方失敗かつ DoH結果も両方 `-` の場合のみ、元URLへの直接GETでフォールバック（成功なら v6のみ要求時は v6列、他は v4列に `ms` を設定し `Host` のみ表示、IPは`-`）。
4. 出力: `IPV4`: 成功→OK(v4のms) / 失敗→DEAD。`IPV6`: 同様。`DUAL`: 両方成功→OK(両ms)、片方→OK(その片方)、なし→DEAD。
5. 判定がOKのときのみ、さらに§3.2(a)で地域コードを取得。
- 詳細文言: `IPv4: {ms:F0}ms` / デュアル文言（リソースキー `Detail_DualOkFmt` 等）。

**(2) `YT_REGION`** (`CheckYouTubeRegionAsync`) — 既定URL `https://music.youtube.com/`:
1. `GET url`（リダイレクト追従）。HTTPコード、最終URL、本文UTF-8を取得。レイテンシ=ヘッダ〜到達までms。
2. gl コード抽出: 正規表現1 `"INNERTUBE_CONTEXT_GL"\s*:\s*"([A-Z]{2})"`、なければ2 `"gl"\s*:\s*"([A-Z]{2})"`。無ければ「不明」(ローカライズ文字列)。
3. **CN判定**（いずれか）: `gl == "CN"` / 本文に `not available in your area` / `not available in your country` / `YouTube Music is not available`（大小無視）/ 最終URLに `unsupported` / HTTP 403。→ ステータス `CN`。
4. `gl`が判明 ∧ HTTP 200 → `OK`。
5. それ以外 → `CN`（「制限/判定不能」詳細）。
6. 例外/タイムアウト → `DEAD`。
- **Premium判定は実装されていない。**【未実装】

**(3) `GEMINI`** (`CheckGeminiUnlockAsync`) — 既定URL `https://gemini.google.com/`:
1. GET。国コード抽出: `,2,1,200,"([A-Z]{2,3})"` → なければ `"countryCode"\s*:\s*"([A-Z]{2,3})"`。
2. 最終URLに `consent.google.com` → `OK`（同意画面は解禁扱い）。
3. **ブロック判定**: 国コードが未対応集合 `{CN,CHN,RU,RUS,BY,BLR,KP,PRK,IR,IRN,SY,SYR,CU,CUB}` に含まれる / 最終URLに `unsupported` or `google.com/gemini/faq` / 本文に `Gemini isn't currently supported`・`isn't available in your country`・`not available in your country` / HTTP 403 → `NG`。
4. HTTP 200 ∧ 国コード判明 → `OK`。それ以外 → `NG`（判定不能）。例外 → `DEAD`。

**(4) `ANTIGRAVITY`** (`CheckAntigravityUnlockAsync`) — 既定URL `https://antigravity.google/`:
- 3リクエストを並列: ①指定URL(GET本文) ②`GET https://daily-cloudcode-pa.googleapis.com/`（`ResponseHeadersRead`、403時のみ本文取得）③`GET https://gemini.google.com/`（国コード取得用）。通信量=①+③。
- ①が到達不可→`DEAD`。
- 国コードは③の本文から Gemini と同じ正規表現で抽出。
- **ブロック判定**: 国コードが未対応集合 / ②が403かつ本文に `UNSUPPORTED_LOCATION` / ①の最終URLに`unsupported` / ①の本文に `not available in your country`・`not currently available in your location` / ①がHTTP 403 → `NG`。
- ②が到達不可 → `NG`。①が200〜399 ∧ 国コード判明 → `OK`。①が200〜399 ∧ ③最終URLが `consent.google.com` → `OK`。それ以外 → `NG`。

**判定系の結果行の組立** (YT_REGION/GEMINI/ANTIGRAVITY): 判定ステータスとは別に対象ホストをDoH解決して並列実行（`Task.WhenAll`）。`DEAD`でなければ IP/Host を設定。DoHで両方`-`の場合はIPモードに応じ v4/v6 の Host のみ設定。レイテンシ = プローブのms（IP値がある列にのみ設定、`round(…,0)`）。`RegionCode` は判定の国コード(`gl`/国)。
- 集計: OK / (CN+NG) / DEAD を数えてタブSummaryに表示。

### 3.4 速度系モード（直列実行：ノード順に1つずつ）
共通: `checkClient` (タイムアウト=MeasureTimeoutMs) と `speedClient` (タイムアウト=14秒、`DirectMaxTimeSeconds(12)+2`) を使用。直列用ポート17890、ノードは `TEST_GROUP` に切替。各ノードの前に PauseGate 待機。ノード切替失敗→ログのみで次のノードへ。
結果行は測定開始時に追加（Status=測定中）。出口国コードを並行取得し、`RegionCode` が `-` の間に適用。

速度単位は **MB/s = バイト数 / 1048576 / 秒**（Mbps ではない）。表示は小数2桁。

#### 3.4.1 HTTPバースト計測 (`HttpBurstMeasurer`) — Google / Twitter画像・動画
引数: `urls[]`, `targetMaxBytes`, `maxSampleSec`, `warmupSec`, `hardTimeoutSec`, `minValidBytes`, `monitorIntervalMs(=UI更新間隔)`, `perStreamRangeBytes`。
1. `urls` の要素ごとに**並列ストリーム**で `GET`（`ResponseHeadersRead`）。`perStreamRangeBytes>0` なら `Range: bytes=0-{N-1}`。非2xxなら最初のエラーコードを記録して終了。
2. 最初に応答したストリームの時刻を `dlStart` とし、TTFB=`round(経過ms,0)`（開始〜ヘッダ受信）。同時に実IP検出(§3.2c)を非同期開始。
3. 各ストリームは 64KiB バッファ(ArrayPool)で読み込み、全ストリーム合計を `totalBytes`、`elapsed<=warmupSec` の間の分を `warmupBytes` に加算。
4. 終了条件: `elapsed >= maxSampleSec` または `totalBytes >= targetMaxBytes` で全体キャンセル。`hardTimeoutSec` でも打ち切り。
5. モニタ（`monitorIntervalMs`毎）: 区間(dt≥0.05s)の `(Δbytes/1048576)/dt` をサンプルとし最大値を `peak` に保持。進捗通知: `curSec>0.05` かつ `curBytes>0` で `curAvg = (curSec > warmup+0.12 ∧ curBytes>warmupBytes) ? (curBytes−warmupBytes)/1048576/(curSec−warmup) : curBytes/1048576/curSec`、`peak=max(peak, curAvg)`、`totalMb=round(curBytes/1048576,2)`。
6. 最終: `finalBytes > minValidBytes` ∧ 開始済みなら成功。`dlSec=max(経過,0.05)`、`avgMbs`は上式と同じ（ウォームアップ除外）、`peakOut=round(max(peak,avg),2)`、`totalMb=round(finalBytes/1048576,2)`。失敗時は最後のHTTPエラーコードを返す。

#### 3.4.2 モード別パラメータ
| モード | 接続先 | 方式 | 上限/制限 |
|---|---|---|---|
| `GOOGLE_SPEED` | URLが空 or `https://www.google.com` → `https://dl.google.com/chrome/install/ChromeStandaloneSetup64.exe`、他は指定URL | バースト: 同URL×**3並列** | targetMax 10MiB / maxSample 3.0s / warmup 0.45s / hardTimeout 8s / minValid 65536B / Range 各4MiB |
| `TWITTER` | ①サイト `GET https://x.com/robots.txt`（本文を4KBバッファで全読み）②画像3URL ③動画3URL | 3段階を順次 | ②targetMax 4MiB/maxSample 1.3s/warmup 0.25s/hard 3.5s/minValid 1024B/Range 各2MiB ③targetMax 6MiB/1.5s/0.30s/3.5s/1024B/Range 各3MiB |
| `GITHUB` | 入力URL（既定 `https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe`）。`github.com/` を含むURLは先に `HEAD` でリダイレクト先を解決（失敗は無視） | 直接DL（§3.4.3） | maxBytes 5MiB |
| `CLOUDFLARE` | 入力URL（既定 `https://speed.cloudflare.com/__down?bytes=5000000`） | 直接DL | maxBytes 3MiB |
| `CUSTOM_URL` | 入力URL | 直接DL | maxBytes は Cloudflare と同じ 3MiB（コード上 `GITHUB` 以外は `CloudflareMaxBytes`） |
| `YT_SPEED` | 入力URL（既定 `https://www.youtube.com/watch?v=gd6l71tK6PY`） | §3.4.4 | |
| `TELEGRAM` | 入力URL（既定 `https://t.me/DC_Speed_Test/68`） | §3.4.5 | |

Twitter 画像URL: `https://pbs.twimg.com/media/HW8EzXvbsAI8r_o?format=png&name=4096x4096`、`.../HW8EzXrbsAcohRR?...`、`.../HYfzftub0AAtzUC?...`。
Twitter 動画URL: `https://video.twimg.com/amplify_video/2110704990339678208/vid/avc1/45000/48000/3840x2160/MosYI3ZbZzfdOyTd.m4s`、`.../48000/51000/3840x2160/ovdSqTKEC_68V5TT.m4s`、`.../24000/27000/3840x2160/OpsmOIAcdAVOsgZq.m4s`。入力URLに `video.twimg.com` を含む場合は動画段のみそのURL×3を使用。

**Twitterサイト段** (`MeasureTwitterSiteAsync`): タイムアウト=max(500,MeasureTimeoutMs)。`x.com` のDoHを並行。`GET https://x.com/robots.txt`、`TTFB=round(ヘッダまで ms)`。HTTP<200 or ≥400 → NG。本文を全読みし `avgMbs=(bytes/1048576)/max(dlSec,0.01)`（peak=avg）、IPは v4優先で採用。
**Twitter行構成**: サイト行(SubOrder=0)・画像行(1)・動画行(2)の3行（画像/動画行の名前は固定ラベル、待機中から開始）。ノード名に倍率が含まれる場合、サブ行に `TrafficMultiplierOverride` を設定。ノード全体の成否 = 3段のいずれかがOKなら成功。進捗に応じて前段を `OK`、次段を `測定中` に遷移。

#### 3.4.3 直接ダウンロード (`MeasureDirectDownloadAsync`)
1. `GET url` に `Range: bytes=0-{maxBytes-1}`。TTFB待機は `max(500, MeasureTimeoutMs)` ms。ステータスが 200/206 以外なら失敗 `HTTP {code}`。
2. ヘッダ受信後 `dlCts.CancelAfter(12s)`。`latencySec = ヘッダまで秒`、最終ホスト=リダイレクト後のURIホスト。実IP検出(§3.2c)を開始。
3. 64KiBずつ読み、`totalBytes < maxBytes` の間継続。0.2秒以上経過毎に区間速度 `sample = Δbytes/dt/1048576` で peak 更新し、UI更新間隔毎に進捗通知。
4. 成功条件 `totalBytes > 102400` ∧ 開始済み。`dlSec=max(経過,0.05)`、`avg=round(totalBytes/dlSec/1048576,2)`、`peak=round(max(peak,avg),2)`、`totalMb=round(totalBytes/1048576,1)`、`latency=round(latencySec,3)`、`dl=round(dlSec,2)`。
5. 失敗時詳細: 「ダウンロードタイムアウト」(`Detail_DirectTimeout`)。
- 結果行: OK 時 `Detail = "[{ipver}] TTFB {latency:F2}s / DL {dl:F2}s"`（倍率≠1 なら通信量を括弧追記）。DEAD 時 `Detail=エラー文`、速度/通信量は null。

#### 3.4.4 YouTube 速度 (`YT_SPEED`)
**事前解析**（測定開始前、最大 `min(3,ノード数)` ノード試行）:
- `TEST_GROUP` を試行ノードに切替→`ResolveYouTubeStreamUrlAsync`（YoutubeExplode）。成功すれば `resolvedYtStreamUrl` を得て**全ノードで直接HTTP計測**（§3.4.3、maxBytes=35MiB）に使用。失敗なら次ノード。ただしエラーに `Requested format is not available` を含めば打ち切り。
- ストリーム選択 (`SelectBestSpeedTestStream`): ①映像のみ(video-only)で `MaxHeight<=1080` のうちビットレート最大 ②なければ muxed のうちビットレート最大 ③なければ全ストリームのビットレート最大。URLに `.m3u8` を含む場合は失敗（「HLS形式のため個別計測へ切替」）。
- マニフェスト取得タイムアウト `max(6000, MeasureTimeoutMs)` ms。動画ID不正→失敗。

**ノード毎の計測**:
1. 直リンクがあれば §3.4.3 で測定（`StartupSec = latencySec`、Detail=`"[IPver] {通信量} (Direct) DL時間：{秒:F1} s"`）。成功ならそのノードは完了。
2. 失敗（または直リンクなし）→ `MeasureYouTubeBurstAsync`:
   - ローカルプロキシ(17890)＋`SocketsHttpHandler`（`UseCookies=false`、証明書検証**無効**(常に許可)、HttpClientタイムアウト無限）で YoutubeExplode クライアントを作成。
   - マニフェスト取得（同上タイムアウト）→ストリーム選択→ `GetAsync(streamInfo)` で開始。最初の読込のタイムアウト `max(3000, MeasureTimeoutMs)` ms。0バイトなら失敗「受信データ不足」。
   - 初回受信時刻 `StartupSec = round(開始〜最初のバイト 秒, 2)`。以降 64KiB 読み込み。最大 `YtMaxDurationSeconds(5.0)` 秒 または `YtTargetMaxBytes(35MiB)` で終了（DLトークンは+2秒の余裕）。0.2秒毎に区間速度でpeak更新、UI更新間隔毎に進捗。
   - 成功条件: `totalBytes>=10240` ∧ `finalSec>0.05`。`avg = (totalBytes/1048576)/finalSec`、`peak=max(measuredPeak, avg)`、`totalMb=totalBytes/1048576`。
   - 失敗時の理由: 取得エラー文 / タイムアウト `(ms / 最終段階)` / 受信データ不足 `(NB / 最終段階)`。
3. 実IPは測定中に最大3回まで `/connections` から検出（未検出なら終了後に再検出）。

**Bot判定時のCookieフォールバック** (`ExecuteWithYtCookieFallbackAsync`): まずCookieなしで実行。失敗かつエラー文に `not a bot` / `Sign in` / `LOGIN_REQUIRED` / `403` / `Forbidden` / `unplayable` を含む場合のみ以下を順に実施（成功か Bot以外のエラーで終了）:
 1. `tools\youtube_cookies.txt`（または exe直下）が無ければバックアップから復元→あれば**Cookie付きで再試行**。
 2. なお失敗かつバックアップが現行と異なれば、バックアップで置換して再試行。
 3. なお失敗なら `refreshCookiesAsync`（§3.6）→ Cookie更新できれば再試行。**Cookie更新は1測定セッションにつき最大1回**。

#### 3.4.5 Telegram 速度 — 「DC1〜DC5」について（重要）
**【確認結果】** 実装は DC1〜DC5 を個別に狙い撃ちするテストではない。**指定された1つの `t.me/{channel}/{msgId}` のメディア（既定 `https://t.me/DC_Speed_Test/68`）を1ノードにつき1回ダウンロード**し、そのメディアが置かれているDC（`doc.dc_id`/`photo.dc_id`）と接続先IPからDC番号(1〜5)を**推定して表示**する。TDLib は使用せず、**MTProto（WTelegramClient）**。DC1〜DC5 の接続先ホスト名/固定IPリストをアプリが保持して接続しているわけではなく、WTelegramClient が決めた接続先IPを後からDC番号に変換している。
- `DC_Speed_Test` チャンネルの各DC用メッセージURLを切り替える仕組み（DCごとのURL一覧）は **【未実装】**。ユーザーがURL欄に各DC用メッセージURLを入力する運用。

**前提設定**: `tools\tg_config.json`（ApiId/ApiHash/Phone。いずれか空なら未設定扱い）。未設定なら設定ダイアログを出し、キャンセルで測定中止。セッションは `tools\tg_session.dat`。
**認証** (`EnsureAuthorizedAsync`): 最初の対象ノードに切替後に実行。`client.Login(phone)` を繰り返し、要求されたステップ（`verification_code`/`password`(2FA)/`name`/`email`/`email_verification_code`）ごとにUIダイアログで入力を取得（入力空はキャンセル扱い）。各ステップのタイムアウト `max(30000, MeasureTimeoutMs)` ms。未対応ステップは例外。

**クライアント設定**: `device_model=Desktop`, `application_version=1.0`, `system_lang_code=en`, `lang_code=en`, `MaxAutoReconnects=2`, `FilePartSize=512KiB`。
**ソケット接続方式** (`TcpHandler` を差し替え): WTelegram が接続しようとする `host:port` を、ローカルmihomo `127.0.0.1:17890` 経由で確立する。
- `IPV6` モードで宛先が IPv4 なら、推定DCに対応する固定IPv6へ置換: DC1 `2001:b28:f23d:f001::a` / DC2 `2001:67c:4e8:f002::a` / DC3 `2001:b28:f23d:f003::a` / DC4 `2001:67c:4e8:f004::a` / DC5 `2001:b28:f23f:f005::a`。失敗時は元の宛先で再試行。
- **SOCKS5**（認証なし）を先に試行: `05 01 00`→応答`05 00`、`CONNECT`(IPv4=0x01/IPv6=0x04/ドメイン=0x03, RFC1928)→応答`05 00`。接続タイムアウト `max(3000, MeasureTimeoutMs)` ms。
- 失敗時（キャンセル以外）**HTTP CONNECT** にフォールバック: `CONNECT {host:port} HTTP/1.1\r\nHost: ...\r\nProxy-Connection: Keep-Alive\r\n\r\n`、応答ヘッダを `\r\n\r\n` まで1バイトずつ読み、ステータス行に ` 200` を含めば成功。
- TCP NoDelay=true。

**計測手順** (`MeasureMediaAsync`):
1. URL を正規表現 `t\.me/([A-Za-z0-9_]+)/(\d+)` で解析。不正→「URL不正」。
2. ログイン確認（`Login`）→ここまでの経過 `latencySec = round(秒,2)`（＝接続レイテンシ。`LatencyMs = round(latencySec×1000)`）。タイムアウト `max(5000, MeasureTimeoutMs)`。
3. `Contacts_ResolveUsername(channel)`（Channelでなければ失敗「メディアなし」）→ `Channels_GetMessages(channel, msgId)`（指定ID優先、なければ先頭のMessage）→ メディア抽出（Document または Photo。なければ「メディアなし」）。タイムアウト `max(5000, MeasureTimeoutMs)`。
4. DL方式の選択:
   - **並列チャンク方式**（`Document` ∧ `doc.size >= 1MiB(=512KiB×2)`）: メディアDC用クライアントを `GetClientForDC(-dc_id)` で取得（失敗時はフォールバック）。**512KiB チャンク × 4 並列ワーカー**（`ParallelChunkWorkers=4`）。各ワーカーは共有オフセットを `Interlocked.Add(512KiB)` で取り、`Upload_GetFile(location, offset, 512KiB, precise:true, cdn_supported:false)`。上限オフセット `min(doc.size, 10MiB + 512KiB×4)`。`Upload_File` 以外（CDNリダイレクト等）や、データ0受信前の `RpcException`(FILE_MIGRATE等)は標準DLへフォールバック。空チャンク/EOF/目標到達で全ワーカー終了。ワーカー毎の瞬間速度 `chunkBytes/chunkSec/1048576` と累計MBをスレッド別表示に使用（UI更新間隔と250msの大きい方で間引き）。
   - **標準方式**: `client.DownloadFileAsync(doc|photo, BurstMeasureStream)`。ディスク書込なしで受信バイトだけ記録するダミーStream（Write で計測し、目標到達で `BurstCompletedException`）。
5. **終了条件**: 累計 `>= 10MiB（TargetMaxBytes）` または 計測開始から `>= 12秒（MaxDownloadSeconds）`。**最初のバイト待ちタイムアウト** `firstByteTimeoutSec = max(5, MeasureTimeoutMs/1000)`（監視タスクが150ms毎に確認、超過で全体キャンセル）。全体 `CancelAfter(firstByteTimeout + 12 + 2)` 秒。
6. **スループット算出**:
   - 計測開始時刻 = **最初にバイトを受信した時刻**（`BurstSpeedTracker._startTs`）。
   - 1秒移動窓: 直近`PeakWindowSeconds=1.0`秒のサンプル（(経過秒, 累計bytes)）を保持（要素>2のとき窓外を削除）。窓の最古との `dt>=0.35s` のとき `windowMbs=(Δbytes/1048576)/dt` で peak 更新。
   - 進捗通知（UI更新間隔毎）: `avg = elapsed>0.1 ? round((total/1048576)/elapsed, 2) : 0`、`peak=round(max(peak,avg),2)`、`MB=round(total/1048576, 2)`。
   - 最終: `finalBytes > 102400 ∧ elapsed > 0.05` なら成功。`elapsed=max(finalElapsed, 0.2)`、**`avgMbs = round(finalBytes/elapsed/1048576, 2)`**、`peak=round(max(peak,avg),2)`、`totalMb=round(finalBytes/1048576,1)`。失敗は「受信タイムアウト」。
7. **接続統計サンプラ**（DL中 300ms 毎）: `GET /connections` で `chains` に当該ノード名を含み、`metadata.destinationIP` が有効IPの接続を集計。`download` バイトが `>=32768` の接続を「アクティブ」とし、接続ID毎に差分から接続別速度（`(Δbytes/1048576)/dt`, 初回は `bytes/1048576/max(0.25, 前回ポーリングからの秒)`）を算出し **スレッド番号を採番**して `スレッドN: … MB/s` ログ表示（並列方式の場合はワーカー別速度を優先表示）。`maxActiveStreams` = アクティブ接続の最大同時数、`IpVersion` = `IPv4`/`IPv6`/`IPv4+IPv6`/`-`。
8. **DC推定** `InferTelegramDcFromIp(ip)`（付録Bのテーブル参照、上から順に評価）。該当なし→0（「DC?」）。表示 `Telegram DC{n}`。最終DC = サンプラ検出 > メディアの dc_id > TCP接続時の検出。
9. 結果行: `Status=OK`、`RegionCode = "DC{n} ({出口国})"`（国なしなら `DC{n}`、DC不明は `DC?`）、`Ipv4/Ipv6/Host`＝宛先IP/`Telegram DC{n}`、レイテンシ列=`round(latencySec×1000)`。`Detail = "[{IPver} x{ストリーム数}] DC{n} | {通信量} | 接続 {latencySec:F2}s"`。失敗は `DEAD`＋エラー文。
10. **スレッド数**: 並列チャンク方式=4固定。標準方式=mihomo接続から検出した同時アクティブ接続数（可変）。

### 3.5 並列実行制御（判定系モード）
- 並列数 `requested = clamp(ParallelConcurrency, 1, 48)`、実際 `concurrency = min(requested, 対象ノード数)`。設定値は再起動不要（次回開始時に反映）。
- スロット `0..concurrency-1`、各スロットに専用 `HttpClient`（ポート `17890+1+slot`、タイムアウト=`max(0.5, MeasureTimeoutMs/1000)`秒）。
- `SemaphoreSlim(concurrency)` で同時実行制限。`ConcurrentQueue<int>` でスロットを払い出し、完了時に返却。
- 各ノードのタスク: `PauseGate.WaitAsync` → セマフォ取得 → スロット取得 → PauseGate再待機 → `ct.ThrowIfCancellationRequested` → `TEST_GROUP_{slot}` へノード切替（失敗なら「切替失敗」ログで終了）→ 30ms待機 → 計測 → UIスレッドで結果行追加・ログ・Summary更新（UI反映前に `ct.IsCancellationRequested` を確認し、キャンセル済なら何もしない）。
- 全タスクを `Task.WhenAll`。終了時に全ワーカー HttpClient を破棄。
- 速度系モードは**ノード単位で逐次実行**（並列なし）。ノード単位の並列度設定は適用されない。
- **キャンセル**: 1つの `CancellationTokenSource`。各 HTTP/ストリーム読込・待機に `CancellationToken` を伝播。`OperationCanceledException` は `ct.IsCancellationRequested` の場合のみ上位へ再スロー、タイムアウト由来のキャンセルは「失敗」として処理。
- **リトライ**: 汎用リトライ機構は**存在しない**。例外: DoHは2サーバー(1.1.1.1→8.8.8.8)を順にフォールバック、Telegramは SOCKS5→HTTP CONNECT フォールバックと `MaxAutoReconnects=2`、YouTube Bot判定時の Cookie 段階的再試行（§3.4.4）、`YT_SPEED` 事前解析の最大3ノード試行。【汎用リトライ未実装】
- 結果行のIP表示: 判定後に `UpdateNodeIpBadges` でノード一覧のバッジを更新。ログのIPタグは `IPV4`: `[v4:{ip}]`、`IPV6`: `[v6:{ip}]`、`DUAL`: `[v4:{ip} / v6:{ip}]`（DEAD時は付けない）。

### 3.6 YouTube Cookie 取得 (`YouTubeCookieService`)
- ログイン判定Cookie名: `LOGIN_INFO`, `SID`, `__Secure-1PSID`, `__Secure-3PSID`（値が空でなく、セッションCookieまたは有効期限が未来）。
- Netscape 形式出力: ヘッダ `# Netscape HTTP Cookie File` / `# Generated by MC2CheckerGui (WebView2)`、各行タブ区切り7列 `domain, includeSubdomains(domainが'.'始まりならTRUE), path(空は"/"), secure(TRUE/FALSE), expiresUnix(セッション=0), name, value`（値のCR/LF除去）、`domain\tpath\tname` 重複はスキップ、domain/name 空はスキップ。0件なら保存失敗。出力時に `#HttpOnly_` は付けない。
- 読込: 空行・`#`始まり(ただし`#HttpOnly_`は接頭辞を剥がしてHttpOnly扱い)、7列未満・期限切れ・重複はスキップ。
- 保存: `tools\youtube_cookies.txt`（UTF-8 BOMなし）＋ `tools\bak\youtube_cookies.txt` に毎回同内容を上書き。
- **サイレント更新** `TrySilentRefreshAsync`: プロファイル(`tools\yt_webview_profile`)が無い→「要ログイン」。WebView2ランタイム無し→エラー。排他ロック下で、画面外(−32000,−32000)・1×1・タスクバー非表示の不可視ウィンドウにWebView2を配置。**WebView2のプロキシは `--proxy-server="http://127.0.0.1:17890"`（ローカルmihomo経由）**。`https://www.youtube.com/` へ遷移し最大15秒ナビ完了待ち→1200ms待機→Cookie出力（ログイン必須）。ログイン無効なら「要ログイン」。
- **ログインダイアログ**: 要ログイン時のみ確認→WebView2ウィンドウ(1020×720)でサインイン(`https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fwww.youtube.com%2F`)。1.5秒間隔でログインCookieを監視し、保存ボタンを強調。ボタン: [サインイン][既定ブラウザで開く][ファイルから取込(Netscape cookies.txt)][キャンセル][保存]。取込: Cookie0件は拒否、ログインCookieなしは確認。
- **移植注意**: WebView2 依存部は移植先のWebViewコントロールで代替が必要。代替が難しい場合は「cookies.txt 取込のみ」で機能縮小可能（その場合は【機能縮小として要確認】）。

---

## §4. メインウィンドウ・スピードテスト画面・結果ペイン

**この章のゴール**: ダークテーマ基盤、起動時白フラッシュ防止、カラー絵文字描画ヘルパー、トップレベルタブ枠、スピードテスト画面全体、および左右分割可能な結果ペインを実装する。

### 4.1 ダークテーマ・白フラッシュ防止・カラー絵文字描画
- **ダークモード統一**: 全ウィンドウ・ダイアログ・タイトルバーをダークで統一。
  - 主要色: BgMain `#1E1E1E` / BgPanel `#252526` / BgInput `#2D2D30` / BgDisabled `#232326` / BgHover `#3E3E42` / Border `#3F3F46` / Text `#E6E6E6` / TextMuted `#8A8A8A` / Accent `#0E639C` / AccentHover `#1177BB`。
  - ステータスバー背景 `#007ACC`・文字白。開始ボタン `#0E70C0`、停止・全切断ボタン `#B92B27`。
  - 状態色: OK `#4EC9B0` / CN `#DCDCAA` / NG `#CE9178` / DEAD `#858585` / 測定中 `#FFD54F` / 警告・エラー `#F44747`。
  - 選択ハイライト色（ノードカード・IPフィルタ行）: 背景 `#1C3347` / 枠線 `#0E639C` または `#2196F3` / 強調文字 `#66C2FF`。
- **起動時の白画面フラッシュ防止**:
  - `MainWindow` および自作ダイアログ（`AppDialog`）のすべてに共通処理（`AttachDarkWindowChrome`）を適用。
  - `SourceInitialized`（ウィンドウハンドル生成直後）で Win32 DWM により `DWMWA_USE_IMMERSIVE_DARK_MODE(20)=1`、`DWMWA_CAPTION_COLOR(35)=0x001E1E1E`（`#1E1E1E`）、`DWMWA_CLOAK(13)=1`（描画完了まで非表示化）を設定。
  - 同時に `WM_ERASEBKGND` をフックしてクライアント領域を `#1E1E1E` の GDI ブラシで塗りつぶし、起動直後・リサイズ時の白フラッシュを防止。
  - `ContentRendered`（最小化起動等で発火しない場合の保険として `Loaded` 後の `ContextIdle`）で `DwmFlush()` を呼んでから `DWMWA_CLOAK=0` で表示。
  - 移植先では「ウィンドウ背景色を初期から `#1E1E1E` にする＋表示前にタイトルバーをダーク化＋初回描画完了後に表示」で同等動作を実現すること。
  - メインウィンドウは `WindowStartupLocation=Manual`、保存位置が仮想スクリーン内(±100/50px)のときのみ復元。
- **カラー絵文字描画ヘルパーの最適化仕様（`EmojiTextHelper`）**:
  - **高速ファストパス**: 文字列を `ReadOnlySpan<char>` で走査し、サロゲートペア・記号領域（`U+2190..U+2BFF`）・異体字セレクタ/ZWJ（`U+200D`, `U+20E3`, `U+FE0F`, `U+3030`, `U+303D`, `U+3297`, `U+3299`）を含まない場合は `Emoji.Wpf` を一切呼び出さず通常の `TextBlock.Text` として直接描画する。
  - **3段階キャッシュ**:
    1. `LastRenderedText`: セルの仮想化リサイクル時に前回と同一文字列が再バインドされた場合は再構築を即スキップ。
    2. `ParsedCache`: 正規表現によるテキスト/絵文字トークン分割結果をキャッシュ（上限 `2048` 件、超過でクリア）。
    3. `EmojiCache`: 絵文字ごとの生成済み `DrawingImage`（`Freeze()` 済み）を共有再利用。

### 4.2 メインウィンドウとトップレベルタブ構成
既定 1180×830、最小 960×600。ルート余白14。構成:
- **行 0 (`*`)**: トップレベル `TabControl`（`MainTopTabControl`、下部余白 `6`）。
  - タブバー帯: 背景 `#1B1B1D`、枠線 `BorderBrushDark`（`1,1,1,0`）、余白 `4,4,4,0`。
  - タブアイテム: 上角丸 `6,6,0,0`、高さ `30`、最小幅 `125`、非選択 `#262629`、ホバー `#313136`、選択時 `#333337`＋上辺2px青アクセント `#2196F3`（結果タブ `ResultPaneControl` と同一デザイン）。
  - コンテンツ枠: 背景 `#1E1E1E`、1px枠線 `BorderBrushDark`。
  - タブ1: **スピードテスト**（`Tab_SpeedTest`: `スピードテスト` / `Speed Test` / `速度测试`、既定選択）
  - タブ2: **コネクション**（`Tab_Connections`: `コネクション` / `Connections` / `连接`、§5 で実装）
- **行 1 (`Auto`)**: 共通ステータスバー（5区画、`#007ACC`）: ステータス文言 | 区切り | 選択タブの Summary | `mihomo: {バージョン or 日付 or 未取得}` ＋更新ボタン(新版あり時は赤「NEW」バッジ `#D83B01`) | 言語選択(日本語=ja / English=en / 简体中文=zh)。

タブ1「スピードテスト」内の行構成（上→下、余白 `8`）:
| 行 | 内容 | 高さ |
|---|---|---|
| 0 | 上段（左右2カラム） | 1.75*（最小285） |
| 1 | 水平スプリッタ | 6 |
| 2 | 結果セクション | 1.45*（最小145） |
| 3 | 水平スプリッタ | 6 |
| 4 | ログ | 0.65*（最小70） |

ペインサイズ（LeftPaneWidth 等）は `settings.json` に保存/復元（§1.4）。

### 4.3 スピードテスト上段 左ペイン
**(a) プロファイル グループ**
- URL 入力 `TxtSubUrl`、ボタン「読込」`BtnLoadSub`（Primary）・「更新」`BtnUpdateSub`。
- プロファイルカード横スクロール一覧 `ListProfiles`（幅205、角丸6。選択時 bg `#1E2B3A`/border `#2196F3`）:
  - 1行目: 名前(Bold 13)＋最終更新の相対時間(10pt `#8E8E93`)＋更新アイコン(更新中は 0.9秒/周で回転)。
  - 2行目: 左=使用量テキスト、右=有効期限。
  - 最下段: ProgressBar 高3 (0–100)。
  - 1分毎に全カード再描画。
  - 右クリックメニュー: 更新 / 削除（**確認なし**。YAMLキャッシュは削除しない。アクティブ削除時は mihomo 停止＆ノード一覧クリア）。**並べ替え機能なし**。
  - 左クリックでアクティブ化（キャッシュ優先、§2.3）。ビジー中は選択/更新/削除無効。
- 操作詳細:
  - 「読込」: URL空→アクティブがあれば再読込、無ければ「URL未入力」。入力あり→欄クリア、同一URL(Ordinal)既存なら強制更新、新規なら名前 `Profile {件数+1}` で追加・強制ダウンロード・アクティブ化。
  - 「更新」: 全プロファイルを順次ダウンロード・保存。アクティブがあれば mihomo 再ロード。0件なら「URL未入力」。

**(b) スピードテスト グループ**
- 測定モード ComboBox（付録A、既定 `PING_204`）。
- テストURL TextBox（Enter で開始）。モードにより既定URL自動入力・読取専用（付録A）。モード切替時、現URLが既定URLのいずれかなら新モードの既定URLに置換（なければ空）。ユーザー入力値は保持。
- 「開始」`BtnStart`（有効条件: 非ビジー ∧ 選択ノード数>0 ∧ mihomo 起動中）、「停止」`BtnCancel`（実行中のみ有効）。

**(c) ノード一覧 グループ**（※DataGridではなくカード型リスト）
1. 絞込 TextBox(AND)＋×、除外 TextBox(OR)＋×。**除外の既定値 `"×2 ipv6"`**。
2. ボタン列: [全選択][全解除][HK][JP][TW][SG][KR][US][SEA][OTHER][×2][IPv6]。選択数ラベル「選択: n / m」。チェック「選択中のみ」「IPv4」「IPv6」。
   - 地域ボタン: 表示中ノードのうち該当すべてが選択済みなら解除、そうでなければ選択（トグル）。
3. ノードカード一覧（折返し横並び、1枚の幅235）: CheckBox＋ノード名（省略表示、ToolTip=全名）＋ `HasIpv6` 時のみ「IPv6」バッジ（bg `#1E3A5F` / border `#4FC3F7` / text `#81D4FA`）。選択時 bg `#1C3347`/border `#0E639C`。IPv4バッジUIは無い。
- `HasIpv4/6` は測定結果のIP文字列から更新（IPv6=':'を含む、IPv4='.'を含み "-" 以外）。
- 絞込: ノード名のみ対象、80ms デバウンス。トークンは半角/全角スペース区切り、大文字小文字無視の部分一致。AND(絞込)=全トークン含む、OR(除外)=いずれか含む。
- 「IPv4」チェック=IPv4を持つノードのみ。ただし**誰もIPv4を持たない状態では「IPv6を持たない」をIPv4とみなす**。
- プロファイル切替時に「選択中のみ」を自動OFF。

### 4.4 スピードテスト上段 右ペイン「MC2 ノードグループ」
- [更新][追加] ボタン、ルーターAPI URL（既定 `http://192.168.50.1:9990`）、Secret（平文TextBox）、状態ラベル（初期=「未取得」）。
- グループ行: [ハンドル(アイコン絵文字＋タイトル太字)] [ノード選択ComboBox(現在ノード, 選択可能時のみ有効)] [削除ボタン]。
- 並べ替え: ハンドルをドラッグ。最小ドラッグ距離で開始、ゴースト表示（`アイコン タイトル — 現在ノード`）、上下端24px以内で12pxずつ自動スクロール、中央線を跨ぐと移動。グループ1個以下はドラッグ不可。
- ComboBox変更: PUT 切替→接続切断→ステータス更新。失敗時はステータスのみ（コンボは戻さない）。初期設定時の変更イベントは無視。
- 追加: 全グループ取得→表示中を除外→名前順→ピッカーダイアログ(440×480、フィルタ入力、チェックリスト `"{GroupName}  [{GroupType}]"`、[追加][キャンセル])。追加分は末尾へ、`RouterGroupNames` 保存。
- 削除: 確認なしで一覧から除去し保存（ルーター側は変更しない）。

### 4.5 スピードテスト中段 結果セクション
**共通設定バー**:
| 項目 | 値 |
|---|---|
| UI更新間隔 | 100/200/**500(既定)**/1000 ms |
| タイムアウト | 数値入力、既定 `5000` ms |
| 警告(Yellow)閾値 | 既定 `400` ms |
| 遅延(Red)閾値 | 既定 `800` ms |
| 並列数 | 8/**12(既定)**/16/24/32/48 |
| IPモード（ラジオ） | `IPV4`(既定) / `IPV6` / `DUAL`(表示「IPv4+IPv6」) |

IPモード可否: `CUSTOM_URL`=DUALのみ / `GITHUB`,`TWITTER`=IPV4のみ / 他=全て可。選択中が無効化されたら DUAL→IPV4→IPV6 の順で自動切替。ビジー中は無効。IPモード変更時、アクティブプロファイルを再ロード（非ビジー時）。

**結果ペイン**: 左ペイン（常時）＋右ペイン（分割時のみ）。分割は「比較」用の2ペイン並列表示であり、**差分/比較の専用ロジックは存在しない**。
- 分割ON: 右が空なら左の最後のタブ(アクティブなら一つ前)を右へ移動、1つしかなければ空タブ新規作成。分割OFF: 右タブを左へ戻す。
- ツールバー: [分割トグル(左のみ)] [クリア] [結果読込(左のみ)]。

**タブ**:
- タイトル: 既定「測定結果」、測定開始時は `"{モード名} ({HH:mm})"`。幅115–220、高30、上辺2pxアクセント線（左 `#2196F3`/右 `#4EC9B0`）、×ボタン、中クリックで閉じる。
- ツールチップ: Title / `yyyy-MM-dd HH:mm:ss` / TargetUrl / Summary（空は省略）。
- コンテキストメニュー: 閉じる / 他を閉じる / 右側を閉じる（測定中タブは「閉じる」不可）。
- 閉じる時、結果あり ∧ 未保存なら Yes/No/Cancel で JSON保存を促す（複数閉じる時は「すべていいえ」付き）。測定中タブは閉じ/クリア不可。クリアは確認なし。
- ドラッグ&ドロップ: 同ペイン内=並べ替え、別ペインへ移動。非分割時、「Y>65 ∧ X>幅の52% ∧ 左タブ>1」で右へドロップ（右48%をハイライト）。
- 左ペインが空になれば空の既定タブを生成。右が空になれば分割解除。

### 4.6 結果グリッド全カラム定義・ソート・フィルタ・コンテキストメニュー
共通: 読取専用、行高26、水平罫線のみ、行/列の仮想化。奇数行 `#252526`、偶数行 `#2A2A2D`、ヘッダ `#333337` SemiBold、選択 `#264F78`。**行全体の色分けはなく、セル単位で着色**。

| # | 列名 | プロパティ(型) | 表示形式 | 幅 | ソートキー | 色/備考 |
|---|---|---|---|---|---|---|
| 0 | ☑(ヘッダに全選択3状態) | `IsSelected`(bool) | CheckBox | 34固定 | IsSelected | サブ行は非表示 |
| 1 | `#` | `IndexText`(string) | SubOrder==0 のみ Index 数字、他は空 | Auto | Index | 右寄せ `#858585` |
| 2 | ノード名 | `Node` | そのまま | Auto | 自然順(StrCmpLogical) | |
| 3 | 判定 | `Status` | OK/CN/NG/DEAD/測定中/他 | Auto | Status | Bold中央、色は下記 |
| 4 | 地域 | `RegionCode` | そのまま | Auto | RegionCode | 中央 |
| 5 | 平均速度 | `AvgSpeed`(double?) | `{0:F2} MB/s`、null→`-` | Auto | 数値 | 中央 |
| 6 | 最高速度 | `PeakSpeed`(double?) | `{0:F2} MB/s` | Auto | 数値 | 中央 |
| 7 | 通信量 | `TotalMbDisplay` | `{TotalMb:F1} MB`。倍率≠1 なら `{raw:F1} MB ({raw×倍率:F1} MB)`。null→`-` | Auto | TotalMb数値 | 中央 |
| 8 | IPv4 | `Ipv4` | そのまま | 125(右ペイン120) | Ipv4 | 中央 |
| 9 | Host (v4) | `Ipv4Host` | そのまま | Auto | Ipv4Host | 省略表示＋ToolTip |
| 10 | 応答(v4) | `Ipv4LatencyMs`(double?) | `{0:F0} ms`、null→`-` | 75(70) | 数値 | SemiBold、遅延色 |
| 11 | IPv6 | `Ipv6` | そのまま | 210(190) | Ipv6 | 中央 |
| 12 | Host (v6) | `Ipv6Host` | そのまま | Auto | Ipv6Host | |
| 13 | 応答(v6) | `Ipv6LatencyMs`(double?) | `{0:F0} ms` | 75(70) | 数値 | 遅延色 |
| 14 | 初回受信 | `StartupSec`(double?) | `{0:F2} s`、null→`-` | 78(75) | 数値 | `#9CDCFE`。`YT_SPEED` タブまたは値を持つ行がある時のみ表示 |
| 15 | 詳細 | `Detail` | そのまま | Auto(最終) | Detail | 省略表示＋ToolTip(空/"-"は無効)。`Detail==「キャンセル」`の行は `#F44747` |

- **ステータス色 (`StatusKind`)**: `OK`/`CN`/`NG`/`DEAD` はその文字列。ローカライズ済み「測定中」文字列と一致 → `TESTING`、それ以外 `OTHER`。色: OK `#4EC9B0`, CN `#DCDCAA`, NG `#CE9178`, DEAD `#858585`, TESTING `#FFD54F`, OTHER 既定色。
- **遅延色**: 入力が null/NaN/負 → `#E6E6E6`。`yellow=YellowThresholdMs`(400)、`red=max(yellow, RedThresholdMs)`(800)。`ms<yellow`→緑 `#4EC9B0`、`ms<red`→黄 `#FFD54F`、以上→赤 `#F44747`。閾値変更時はグリッド再描画。
- **IP列の可視制御**: IPv4 3列(8–10)、IPv6 3列(11–13)の表示切替。開始時はモード指定(v4表示=`mode!="IPV6"`、v6表示=`mode!="IPV4"`)。結果表示時は、行に有効値(`-`/空以外)が1つでもあれば該当列を表示、双方なしなら設定IPモードに従う。非表示列は Width=0。
- **ソート**:
  - ヘッダクリックで **降順→昇順→解除** の3状態循環。ヘッダに▲/▼を付与。
  - **グループ単位ソート**: 同じ `Index` の行（Twitter の3行など）は常に隣接し `SubOrder` 昇順。グループ代表値で並べる。
    - 数値列(AvgSpeed, PeakSpeed, TotalMb, Ipv4/6LatencyMs, StartupSec): 降順=グループ内最大、昇順=最小。null は常に末尾。同値は Index 順。
    - Node: 親行(SubOrder=0)の自然順比較。
    - Status: グループ内最良ステータス（OK=1<CN=2<NG=3<他=4）の行の Status 文字列を OrdinalIgnoreCase で比較（※rank順ではなく文字列比較。元実装の挙動）。
    - 他の文字列列: 親行の値。空/"-" は常に末尾。OrdinalIgnoreCase。
    - `IsSelected`: 親行の bool。`#`: Index。
- **フィルタバー（各ペイン上部、状態はタブ毎）**:
  - 絞込(AND, 120幅)＋×、除外(OR)＋×。
  - 速度下限: 種別 ComboBox(`AVG_SPEED`平均/`PEAK_SPEED`最大) ＋ 数値(数字と小数点1つのみ) MB/s、`>=` 判定。
  - 遅延上限: 種別(`IPV4_LATENCY`/`IPV6_LATENCY`) ＋ 数値 ms、`<=` 判定。
  - 件数表示「表示: {表示行数} / {全行数}」（`#9CDCFE`）。
  - 検索対象テキスト: `Node, Status, RegionCode, Ipv4, Ipv4Host, Ipv6, Ipv6Host, AvgSpeed(F2), PeakSpeed(F2), TotalMb(F1), Ipv4LatencyMs(F0), Ipv6LatencyMs(F0)` をスペース連結（**Detail は除外**）。
  - **判定はグループ単位**（同一Indexの全行を結合）。除外一致→非表示、絞込不一致→非表示。数値フィルタ: 速度=グループ内最大、遅延=グループ内最小で判定、null は不合格。
  - 入力は60msデバウンス、Enter/フォーカス喪失で即時反映、コンボ変更は即時。
  - **左ペインのみ**: フィルタで非表示になったノードを、400msデバウンス後（Enter/フォーカス喪失は即時）にノード一覧の選択から自動解除。
- **選択連動**: 行CheckBox ⇔ ノード一覧 `IsSelected` ⇔ 全タブ全行の同名ノード `IsSelected` を双方向同期。ヘッダCheckBoxは表示中の primary 行を全選択/全解除（3状態）。
- **グリッド コンテキストメニュー**:
  - 割当（単一行選択時のみ）: 「手动切换」「YouTube」「Google」「AI」「GitHub」「Chat」「Twitter(X)」への割当（実際のグループ名は `♻️ 手动切换`, `📹 YouTube`, `🔍 Google`, `🤖 AI`, `🐱 GitHub`, `📲 Chat`, `🐦 Twitter(X)`）。§2.4 参照。
  - コピー（クリックしたセル。複数行は同列を改行結合）、全てコピー（表示中のテキスト列をタブ区切り、行は改行。チェック列除く）。
  - キーボード: Shift+F10/アプリケーションキーでメニュー。

### 4.7 ログ領域と操作フロー（状態遷移）
**ログ領域**:
- 1行 = `[HH:mm:ss] {msg}`。等幅(Consolas 12)、折返し、複数選択可、Ctrl+C で選択行を改行結合コピー、「クリア」ボタン（確認ダイアログ→表示クリア＋**全ログファイル削除**）。
- UI保持上限 3000 行。**3300 行超で古い行を 3000 行まで削除**。追記時に末尾へ自動スクロール（スクロール位置保持なし）。
- 行は `BaseText`(不変)＋可変 `Text`。進行中行（DL速度表示など）は `BaseText + suffix` に更新（`UpdateLogSuffix`）。

**ユーザー操作フロー（状態遷移）**:
```
[Idle]
  ├─ 「読込/更新」→ [Loading] → (成功) [Ready: ノード一覧あり, mihomo起動中] / (失敗) [Idle]+エラー表示
[Ready]
  └─ 「開始」(選択ノード>0) → 検証 → [Running]
[Running]
  ├─ 正常完了 → ステータス「Ready」→ [Ready]
  ├─ 「停止」/Esc → 確認ダイアログ(Escは一時停止しYes/No) → Yes: CancellationToken.Cancel → [Cancelling] → [Ready]
  └─ 例外 → ステータス「エラー終了」＋ログ → [Ready]
```
開始処理:
1. mihomo未起動→「購読未読込」ダイアログで中止。選択ノード0→「ノード未選択」。
2. `YT_SPEED`/`GITHUB`/`CLOUDFLARE`/`CUSTOM_URL` でURL空→「URL未入力」ダイアログ。
3. 新規結果タブ作成(`PrepareTabForNewMeasurement`)、UIを実行中状態に（ビジー、開始無効/停止有効、IPモード等ロック）、`PauseGate` を Resume、新 `CancellationTokenSource` 作成。
4. ルーターの `漏网之鱼` を一時DIRECT化（§2.4）。
5. モード別ランナー実行（§3.3 / §3.4）。
終了処理(finally):
- キャンセル時: 結果行のうち状態が「測定中」「待機中」の行を `Status="-"`, `Detail="キャンセル"`（固定文言 `Status_RowCancelled`）に更新。ステータス「キャンセル」＋完了ログ(`FormatCompletionLog`)。
- `漏网之鱼` 復元、実行中タブ解除、結果再描画、タブセッション保存(`tabs_session.json`)、UIを待機状態へ、選択数更新、CTS破棄。
- 完了ログ: 全行の `BilledTotalMb`（倍率適用後）合計。≥1024MBならMBとGB併記、>0ならMB、0以下は基本メッセージのみ。
- キーボード: Esc = 停止（実行中のみ、確認付き）。テストURL欄で Enter = 開始。ダイアログ = Y/N/C(/L=すべていいえ) ショートカット。

---

## §5. 「コネクション」タブ・設定/IPフィルタダイアログ・全体結合

**この章のゴール**: コネクションタブの UI・リアルタイムポーリング・高速スクロール最適化・2つの専用ダイアログ（複数 IP フィルタ／列カスタマイズ）・右クリック列幅自動調整を実装し、アプリ全体を完成させる。

### 5.1 コネクションタブのツールバー（全要素日英中ローカライズ対応）
上部ツールバー（背景 `#252526`, 枠線 `#3F3F46`, 角丸 `4`, パディング `8,6`, 下余白 `6`）に左から順で配置する:

1. **状態フィルタ（角丸カプセル型セグメントボタン＋件数表示）**:
   - 外枠角丸 `14`（背景 `#161618` / 枠線 `#34343A` / 余白 `3`）の中に3つのセグメントボタン（角丸 `11`、パディング `12,3`、選択時は白ピル `#EDEDEF`＋黒文字 `#141416`、非選択時は透過＋`#A0A0A6`）を横並び配置する。
   - `ACTIVE`（既定選択）：`アクティブ {0}` / `Active {0}` / `活跃 {0}`（現在アクティブな接続のみ表示）
   - `CLOSED`：`クローズ {0}` / `Closed {0}` / `已关闭 {0}`（切断済み・終了済みの接続履歴のみ表示、最大 `MaxClosedConnections = 500` 件保持）
   - `ALL`：`全て {0}` / `All {0}` / `全部 {0}`（アクティブ・切断済みの両方を表示）
2. **IPフィルタボタン（`BtnConnIpFilter`、高さ `28`、左余白 `10`）**:
   - ラベルは未絞り込み時 `IPフィルタ` / `IP Filter` / `IP 筛选`、個別 IP 選択時は `IPフィルタ ({N})` / `IP Filter ({N})` / `IP 筛选 ({N})`。
   - クリックで **IPフィルタダイアログ（`ConnectionIpFilterDialog`）** をモーダル表示する（§5.3）。
3. **検索ボックス（`TxtConnSearch`、幅 `280`、高さ `28`＋クリアボタン `×`）**:
   - **全テキスト列**（ホスト、ルール/宛先、代理チェーン、DL/UL速度、DL/UL量、接続時間、プロトコル、タイプ、プロセス名、プロセスパス、ルール名、出站ノード、送信元、スニッフホスト、宛先IP、宛先ポート）を連結したキャッシュ文字列 `SearchTarget` に対し、正規表現（`RegexOptions.IgnoreCase | RegexOptions.Compiled`）でリアルタイム絞り込みを行う（`60ms` デバウンス）。不正な正規表現の入力途中は大小文字無視の部分一致に自動フォールバックする。
4. **右端操作ボタン群**（左から順、高さ `28`）:
   - **MC2を開く（`BtnConnOpenMc2`: `MC2を開く` / `Open MC2` / `打开 MC2`）**: クリックで既定の外部ブラウザ（`UseShellExecute = true`）にて `http://192.168.50.1:9990/ui/zashboard/#/` を開く。
   - **設定（`BtnConnSettings`: スパナ＆ドライバー交差アイコン＋テキスト `設定` / `Setting` / `设置`）**: クリックで **コネクション設定ダイアログ（`ConnectionColumnsDialog`）** を開き、テーブル表示列の追加・削除・並び替えを行う（§5.4）。
   - **一時停止 / 再開（`BtnConnPauseToggle`: `⏸ 一時停止` / `▶ 再開`）**: 1秒間隔の自動ポーリング更新を一時停止・再開する。
   - **更新（`Btn_Update`: `更新` / `Update` / `更新`）**: スクロール抑制（`_lastUserScrollTick`）をリセットして即時 `GET /connections` を実行する。
   - **選択切断（`Conn_CloseSelected`: `選択切断` / `Close Selected` / `断开所选`）**: 選択中のアクティブ接続に対して `DELETE /connections/{id}` を実行する。
   - **全切断（`Conn_CloseAll`: `全切断` / `Close All` / `断开全部`、`#B92B27`）**: `DELETE /connections` を実行して全アクティブ接続を切断する。

### 5.2 コネクション一覧グリッド（`GridConnections`: `DataGrid`）と高速化仕様
- **20種類のカスタマイズ可能カラム**（キー・日英中見出し・対応データ・既定表示・カラー絵文字有無）:
  | キー | 日 / 英 / 中 | 内容 | 既定表示 | 既定幅 | カラー絵文字 |
  |---|---|---|---|---|---|
  | `Host` | ホスト / Host / 主机 | `metadata.host`（空なら `destinationIP`）＋`:destinationPort`（IPv6は `[addr]:port`） | ○ (1) | 250 | ✕ |
  | `Close` | 切断 / Close / 关闭 | 行単位の `×` ボタン（クリックで `DELETE /connections/{id}`） | ○ (2) | 50 | ✕ |
  | `RuleDest` | ルール / 宛先 / Rule / Dest / 规则 / 目标 | `rulePayload` ありなら `{rule} ({rulePayload})`、なしなら `{rule}` | ○ (3) | 200 | ✕ |
  | `Chains` | 代理チェーン / Chains / 代理链 | `chains` 配列を逆順にし ` ◎ ` で連結 | ○ (4) | 270 | ○ |
  | `DlSpeed` | DL速度 / DL speed / 下载速度 | 前回スナップショットとのバイト差分 ÷ 経過秒（`B/s`〜`GB/s`） | ○ (5) | 95 | ✕ |
  | `UlSpeed` | UL速度 / UL speed / 上传速度 | 前回スナップショットとのバイト差分 ÷ 経過秒（`B/s`〜`GB/s`） | ○ (6) | 95 | ✕ |
  | `DlTotal` | DL量 / DL / 下载 | 累計ダウンロード量（`B`〜`TB`） | ○ (7) | 85 | ✕ |
  | `UlTotal` | UL量 / UL / 上传 | 累計アップロード量（`B`〜`TB`） | ○ (8) | 85 | ✕ |
  | `Duration` | 接続時間 / Connect time / 连接时间 | `start` 時刻からの経過時間（`Xs` / `Xm Ys` / `Xh Ym`） | ○ (9) | 80 | ✕ |
  | `Protocol` | プロトコル / Protocol / 协议 | `{NETWORK} / {Type}`（`Type` 空なら `{NETWORK}`） | ✕ | 115 | ✕ |
  | `Type` | タイプ / Type / 类型 | `metadata.type`（例: `HTTP`, `Socks5`, `Inner`） | ✕ | 85 | ✕ |
  | `Process` | プロセス / Process / 进程 | `metadata.processPath` のファイル名部分 | ✕ | 140 | ✕ |
  | `RuleOnly` | ルール / Rule / 规则 | `rule` のみ | ✕ | 130 | ✕ |
  | `Outbound` | 出站ノード / Outbound / 出站节点 | `chains[0]`（最終出口ノード名） | ✕ | 210 | ○ |
  | `SourceIp` | 送信元IP / Source IP / 源IP | `metadata.sourceIP`（空の場合は `"Inner"` と表示） | ✕ | 130 | ✕ |
  | `SourcePort` | 送信元ポート / Source port / 源端口 | `metadata.sourcePort` | ✕ | 90 | ✕ |
  | `SourceFull` | 送信元 / Source / 源地址 | `{SourceIp}:{sourcePort}`（ポート空なら `{SourceIp}`） | ✕ | 150 | ✕ |
  | `SniffHost` | スニッフホスト / Sniff host / 嗅探主机 | `metadata.host` | ✕ | 200 | ✕ |
  | `DestIp` | 遠端アドレス / Remote address / 远端地址 | `metadata.destinationIP` | ✕ | 135 | ✕ |
  | `DestPort` | 遠端ポート / Remote port / 远端端口 | `metadata.destinationPort` | ✕ | 85 | ✕ |

- **3段階ソート（1. 昇順 `▲` → 2. 降順 `▼` → 3. なし）**:
  - 列ヘッダクリックで **`1. 昇順 ▲` → `2. 降順 ▼` → `3. なし`** の3状態を循環する（結果一覧の降順スタートとは順序が異なる点に注意）。
  - `DlSpeed`, `UlSpeed`, `DlTotal`, `UlTotal`, `SourcePort`, `DestPort` は数値比較、`Duration` は `start` 時刻比較（開始時刻が古いほど長い）、その他は `StringComparison.OrdinalIgnoreCase` で比較する。
- **高速スクロール最適化アーキテクチャ（無遅延スクロール要件）**:
  - 絵文字描画が必要な列（`Chains`, `Outbound`）と `Close` 列以外の全テキスト列は最軽量な `DataGridTextColumn`（`Seal()` 済みスタイル＋フリーズ済みブラシ）で構築する。
  - `EnableRowVirtualization="True"`, `VirtualizingPanel.VirtualizationMode="Recycling"`, `ScrollViewer.CanContentScroll="True"`, `VirtualizingPanel.CacheLength="8,8"` を有効化し、WPF でレイアウト負荷を高める `VirtualizingPanel.ScrollUnit="Pixel"` は使用しない。
  - 全件を保持する `_masterConnections`（`List<ConnectionItem>`＋`Dictionary<string, ConnectionItem>`）と表示専用の `BulkObservableCollection<ConnectionItem>`（`_displayedConnections`）を分離し、新規行の初期文字列構築（`InitializeStaticDisplay`）は `Task.Run` でバックグラウンド実行する。
  - 通常ポーリング時は全件再描画（`Reset`）を行わず、表示コレクションに対して差分（消えた行の `RemoveAt`、新規行の `Insert`、順序ずれの `Move`）のみを適用してスクロール位置と選択状態を維持する（差分が大きい場合のみ `ReplaceAll`）。
  - タイマーは `DispatcherPriority.Background` で `1000ms` 間隔で動作し、マウスホイール（`PreviewMouseWheel`）および `ScrollViewer.ScrollChanged` 検知時から **600ms 間** は UI 更新を完全にスキップする。
- **複数選択・クリップボードコピー・列幅自動調整（右クリックメニュー）**:
  - `SelectionMode="Extended"`（`Ctrl` / `Shift` 複数選択、`Ctrl+A` 全選択、`Ctrl+C` 表示順 TSV コピー、ステータスバーへコピー件数通知）。
  - 右クリック時（セル上・ヘッダ上どちらでも対象列を自動特定）のコンテキストメニュー項目:
    1. `選択行をコピー (Ctrl+C)` / `Copy Selected Rows (Ctrl+C)` / `复制所选行 (Ctrl+C)`
    2. `選択したホストのみコピー` / `Copy Selected Hosts Only` / `仅复制所选主机`
    3. `すべて選択 (Ctrl+A)` / `Select All (Ctrl+A)` / `全选 (Ctrl+A)`
    4. `選択した接続を切断` / `Close Selected Connections` / `断开所选连接`
    5. `列サイズを自動調整` / `Auto-fit Column Width` / `自动调整列宽`: 右クリックした列の幅を `FormattedText` で計測し、「表示中全行（画面外含む）の最長テキスト幅（＋余白 `18px`、絵文字列は `28px`）」と「列名 + `▲`/`▼` の幅（＋余白 `24px`）」の大きい方（`46..900px` にクランプ）へ調整する。
    6. `全列サイズを自動調整` / `Auto-fit All Column Widths` / `自动调整所有列宽`: 全表示列に対して同上の自動調整を一括実行する。
- **下部サマリーバー**:
  - 現在のアクティブ接続数、合計 DL/UL 速度、Mihomo 全体累計 DL/UL 量（`downloadTotal` / `uploadTotal`）、メモリ使用量（`memory`）を1行で表示する。

### 5.3 IPフィルタダイアログ (`ConnectionIpFilterDialog`, 420×480)
- **リアルタイム更新**: ダイアログ表示中も 1 秒タイマー（`DispatcherPriority.Background`）で現在接続中の全送信元 IP（`Inner` / IPv4 / IPv6）を取得し、新規 IP が検出されたら既存のチェック状態・スクロール位置・検索ボックスの絞り込み状態を維持したまま `Inner → IPv4 → IPv6` 順（`Inner` ランク0、IPv4 ランク1、IPv6 ランク2、同一ランク内は `Ordinal` 昇順）の正しい位置へ自動挿入する。
- **排他・複数選択ルール**:
  - 先頭に「全て（`All` / `全部`）」＋区切り線、その下に `Inner`、IPv4 アドレス一覧、IPv6 アドレス一覧を配置する。
  - 「全て」は単独選択のみ（チェックすると個別 IP のチェックがすべて自動解除される）。
  - 個別の `Inner` / IPv4 / IPv6 は複数選択上限なし（1つでもチェックすると「全て」が自動解除され、すべての個別チェックを外すと自動的に「全て」に戻る）。
  - チェックオンの行はダークブルーハイライト（背景 `#1C3347` / 枠線 `#2196F3` / 文字 `#66C2FF` SemiBold）で強調表示する。
  - 上部検索ボックスで IP リストを部分一致絞り込みでき、「確定（`Confirm` / `确定`）」押下で接続一覧へ即座に反映する（デフォルトは「全て」＝空セット）。

### 5.4 コネクション設定ダイアログ (`ConnectionColumnsDialog`, 540×560)
- 左ペイン「**アクティブ** / **Active** / **已启用**」（現在表示中の列・件数バッジ付き）と右ペイン「**利用可能** / **Available** / **可用**」（非表示の列・件数バッジ付き）の2ペイン構成。
- 各項目は角丸 `14` のピル型カード（左端グリップ `=`、中央ラベル、右端 `×` または `+` ボタン）で表示。
- **操作方法**:
  - **ドラッグ＆ドロップ**: カードの任意箇所（テキスト要素上を含む）を掴んでドラッグすると、カーソルに追従する半透明フローティングゴーストカード（背景 `#28384A` / 枠線 `#3794FF`）とドロップ挿入位置を示す青い水平ライン（`3px`）が表示され、上下端 `28px` 以内で自動スクロールする。ドロップ時に同ペイン内の並び替え、または左右ペイン間の追加・削除が確定する（アクティブ列は最低1列必須）。
  - **ボタン操作**: アクティブ側の `×` で利用可能へ移動、利用可能側の `+` でアクティブ末尾へ追加。
  - **下部ボタン**: 左端に「既定に戻す / Reset / 恢复默认」、右端に「保存 / Save / 保存」（確定して `AppSettings.ConnectionVisibleColumns` に永続化）と「キャンセル / Cancel / 取消」。

### 5.5 全体結合・起動終了シーケンス
- **起動時**: `settings.json` 復元 → ウィンドウ表示 → 過去ログ読込・ルーターグループ取得・mihomo 新版確認を並列実行 → アクティブプロファイルがあれば自動ロード → `tabs_session.json` 復元。
- **言語切替時**: `LocalizationService.SetLanguage` → スピードテスト結果グリッドヘッダ更新 → `RefreshConnectionsLocalization()`（セグメントボタン・IPフィルタボタン・列ヘッダ・右クリックメニュー再構築）→ `settings.json` 保存。
- **終了時**: `tabs_session.json`・`settings.json` 保存 → コネクションタイマー停止 → `mihomo` プロセス停止 → ログ書込キューを最大2秒待機してフラッシュ。

---

## §6. 現時点での未実装・仮実装（TODO）リスト

コード内の `TODO/FIXME/NotImplemented` は **0件**。以下は「コード上確認できない/存在しない」項目。

| # | 項目 | 状況 | 移植時の対応 |
|---|---|---|---|
| 1 | 独自YAMLパーサー・プロトコル別パラメータ検証・不正ノードスキップ | **存在しない**（mihomo 任せ） | mihomo 継続なら不要。mihomo を使わない設計にする場合は全面新規（Shadowsocks/VMess/VLESS/Trojan/Hysteria2等のプロキシ実装）で規模極大 |
| 2 | URIスキーム(`vmess://`等)/Base64購読のデコード | 存在しない | 必要なら新規 |
| 3 | YouTube Premium 判定 | 存在しない（地域判定のみ） | 仕様化されていないため要件確認 |
| 4 | Telegram DC1〜DC5 個別測定（DC別URL一覧/自動巡回） | 存在しない（1URL・DC推定表示のみ） | 必要なら DC別メッセージURLの管理とDC別ループを新規実装 |
| 5 | 汎用リトライ（指数バックオフ等） | 存在しない | 必要なら新規 |
| 6 | 結果「比較（diff）」機能 | 存在しない（2ペイン表示のみ） | 2ペイン表示を実装 |
| 7 | Mihomo 実行ファイルのハッシュ/署名検証 | 存在しない | セキュリティ上の補完を検討（要確認） |
| 8 | ルーターSecretの暗号化保存 | 平文保存 | 補完を検討 |
| 9 | プロファイルの並べ替え / YAMLキャッシュ削除 / 削除確認 | 存在しない | 現仕様通りで可 |
| 10 | `MihomoPath` の UI 編集 | 不可（自動保存のみ） | 現仕様通りで可 |
| 11 | 設定/ログ保存失敗の通知 | 例外握りつぶし | 現仕様通りで可 |
| 12 | Windows固有部分: DWMダーク化・白フラッシュ防止, `StrCmpLogicalW`, Emoji.Wpf, WebView2, `Process.MainModule` による同一パスの mihomo 終了 | WPF/Win32依存 | クロスプラットフォーム対応時は代替実装（自然順比較は自前、プロセス終了はOS別） |
| 13 | `mihomo.exe` 前提（Windows amd64 アセット選択固定） | Windows限定 | Avalonia でLinux/macOSを対象にする場合はアセット選択・実行名を拡張（新規） |
| 14 | 一部ログ文言のローカライズ漏れ（`[Cookie]`, `[事前解析]`, `DL時間：`, `スレッドN:`, `合計:`, `DC{n}ダウンロード計測中...` 等） | 日本語固定 | 移植時にリソース化（任意） |
| 15 | `CUSTOM_URL` の最大バイト数が `CloudflareMaxBytes`(3MiB) 流用 | 仮実装的挙動 | 仕様として固定するか専用定数化 |
| 16 | `Status` ソートが rank 順ではなく文字列順 | 元実装の挙動 | 仕様通り再現するか rank 順へ修正するか要確認 |
| 17 | コネクションタブの列幅永続化 | **未実装**（表示列リスト `ConnectionVisibleColumns` のみ永続化、列幅は起動時既定値・右クリック自動調整で変更） | 必要なら `Dictionary<string, double>` で列幅保存を追加 |

---

## 付録A. 計測モード一覧

| Tag | 表示名(ja) | 既定URL | URL欄 | IPモード可否 | 実行形態 |
|---|---|---|---|---|---|
| `PING_204` (既定) | Gstatic Ping (204) | `http://www.gstatic.com/generate_204` | 編集可 | 全可 | 並列 |
| `GOOGLE_SPEED` | Google Speed Test | `https://www.google.com/` | 編集可 | 全可 | 直列 |
| `YT_REGION` | YouTube Region | `https://music.youtube.com/` | 読取専用 | 全可 | 並列 |
| `YT_SPEED` | YouTube Speed Test | `https://www.youtube.com/watch?v=gd6l71tK6PY` | 編集可 | 全可 | 直列 |
| `GEMINI` | Gemini Unlock | `https://gemini.google.com/` | 読取専用 | 全可 | 並列 |
| `ANTIGRAVITY` | Antigravity Unlock | `https://antigravity.google/` | 読取専用 | 全可 | 並列 |
| `GITHUB` | GitHub Speed Test | `https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe` | 編集可 | IPv4のみ | 直列 |
| `TWITTER` | Twitter(X) Speed Test | `https://x.com/` | 編集可 | IPv4のみ | 直列 |
| `TELEGRAM` | Telegram Speed Test | `https://t.me/DC_Speed_Test/68` | 編集可 | 全可 | 直列 |
| `CLOUDFLARE` | Cloudflare Speed Test | `https://speed.cloudflare.com/__down?bytes=5000000` | 編集可 | 全可 | 直列 |
| `CUSTOM_URL` | Custom Speed Test | なし | 編集可 | DUALのみ | 直列 |

---

## 付録B. 定数・正規表現一覧

### B.1 主要定数
| 定数 | 値 |
|---|---|
| mihomo mixed-port(直列用) | 17890 |
| ワーカー用ポート | 17891〜17938 (48本) |
| mihomo API | `127.0.0.1:19090` |
| MC2 Zashboard URL | `http://192.168.50.1:9990/ui/zashboard/#/` |
| コネクション クローズ履歴保持上限 | `500` 件（`MaxClosedConnections`） |
| コネクション スクロール中の更新抑制時間 | `600` ms |
| セレクタグループ | `TEST_GROUP`, `TEST_GROUP_0`〜`_47` |
| 最大並列 / 既定並列 | 48 / 12 |
| 計測クライアント 接続タイムアウト | 3秒 |
| 購読DL タイムアウト | 接続10秒 / 全体25秒 |
| 購読 User-Agent | `clash-verge/v1.7.7` |
| ブラウザ UA | Chrome/131.0.0.0 (Windows NT 10.0; Win64; x64) |
| `DirectMaxTimeSeconds` | 12.0 |
| `YtMaxDurationSeconds` / `YtTargetMaxBytes` | 5.0 s / 35MiB |
| `BufferSize` | 65536 |
| Telegram: 目標量 / 最大時間 / チャンク / 並列 / 窓 | 10MiB / 12s / 512KiB / 4 / 1.0s |
| Gemini/Antigravity 未対応国 | CN,CHN,RU,RUS,BY,BLR,KP,PRK,IR,IRN,SY,SYR,CU,CUB |
| UI ログ保持 / 削除トリガ | 3000 行 / 3300 行超 |
| ログファイル保持 | 30日 |
| ログ起動時読込 | 最大3000行 |
| DoHキャッシュ / Emojiパースキャッシュ | 5分・最大2048件 / 最大2048件 |
| 単位 | MB = 1048576 bytes、速度 = MB/s |

### B.2 Telegram DC 推定 IP プレフィックス（先頭一致、上から順に評価）
評価順が重要（DC4 の `149.154.167.9` を DC2 の `149.154.167.` より先に判定）。

| DC | IPv4 プレフィックス | IPv6 プレフィックス |
|---|---|---|
| 5 | `91.108.56.` `91.108.57.` `91.108.58.` `91.108.59.` | `2001:b28:f23f:f005:` |
| 1 | `149.154.175.5` | `2001:b28:f23d:f001:` |
| 3 | `149.154.175.1` | `2001:b28:f23d:f003:` |
| 4 | `149.154.167.9` `91.108.4.` | `2001:67c:4e8:f004:` |
| 2 | `149.154.167.` `149.154.164.` `149.154.165.` `149.154.166.` | `2001:67c:4e8:f002:` |

### B.3 通信量倍率 (`RegionMatcher.GetTrafficMultiplier`)
ノード名から課金倍率を推定。null/空→1.0。以下を順に試し、最初の有効値(0.1 ≤ 値 ≤ 20.0)を返す。全角数字(０-９)・全角小数点(．)は半角へ正規化。
1. 記号接頭 `[×✕✖＊*]\s*(数字(.数字)?)`（後続が数字でない）
2. 英字接頭 `(?<![A-Za-z])[xX]\s*数字`（後続が英数字でない）
3. 接尾 `(?<![A-Za-z0-9])数字\s*[×xX✕✖＊*]`（後続が英数字でない）
4. `数字\s*倍`
5. 文字列「二倍」→2.0、「三倍」→3.0、「半倍」→0.5。それ以外 1.0。
`HasNonUnitMultiplier(m)` = 有限 ∧ >0 ∧ `|m−1| ≥ 0.001`。詳細文言の通信量 `FormatDetailTraffic(rawMb, node, fmt)` = `"{raw} MB"`、倍率≠1 なら実課金量(raw×倍率)を併記（リソース `Detail_TrafficWithActualFmt`）。

### B.4 地域ボタン用ノード名判定 (`RegionMatcher.IsMatch`, 大小無視)
- HK=`香港|HK|Hong\s*Kong|🇭🇰`
- JP=`日本|JP|Japan|东京|東京|大阪|Tokyo|Osaka|🇯🇵`
- TW=`台湾|台灣|TW|Taiwan|台北|臺北|🇹🇼`
- SG=`新加坡|狮城|獅城|SG|Singapore|🇸🇬`
- KR=`韩国|韓國|KR|Korea|首尔|首爾|Seoul|🇰🇷`
- US=`美国|美國|US|USA|United\s*States|洛杉矶|圣何塞|西雅图|纽约|硅谷|芝加哥|达拉斯|🇺🇸`
- SEA=`马来西亚|馬來西亞|马来|MY|Malaysia|泰国|泰國|TH|Thailand|越南|VN|Vietnam|菲律宾|菲律賓|PH|Philippines|印尼|印度尼西亚|ID|Indonesia|柬埔寨|KH|老挝|缅甸|文莱|🇲🇾|🇹🇭|🇻🇳|🇵🇭|🇮🇩`
- X2=`(?:[×xX✕✖＊*]\s*[2２](?:\.0)?|[2２](?:\.0)?\s*[×xX✕✖＊*]|[2２]倍|二倍)(?![0-9０-９])`
- IPV6=`(?:ipv6|(?<![a-zA-Z0-9])v6(?![0-9]))`
- OTHER = HK/JP/TW/SG/KR/US/SEA のいずれにも該当しない。未知キー→false。