# ytb-downloader-csharp

Python 実装 `ytb-downloader` の C#/.NET (WPF + NotifyIcon) 移行プロジェクト。

## 状態

- 移植順 `queue → clipboard → core → TrayApp+ControlWindow → ToastWindow → config → main` の実装が完了。
- 既存 Python 実装は `E:\_library\projects\ytb-downloader` にそのまま維持。
- yt-dlp CLI + ffmpeg を外部実行する構成（`IDownloadBackend` で抽象化）。

## 要件

- Windows
- .NET SDK 9.0（`net9.0-windows`。SDK 10 導入時は `TargetFramework` を `net10.0-windows` に変更可）
- 実行時: `yt-dlp`, `ffmpeg`/`ffprobe`（既存運用に合わせて配置）

## ビルド

> **注意**: .NET SDK インストール/restore/build/publish はディスク使用量が 100MB を超える可能性があります。実行前に AGENTS.md の承認手順に従ってください。

```powershell
dotnet build src/YtbDownloader/YtbDownloader.csproj -c Release
```

## Publish

`src/YtbDownloader` で実行します。

```powershell
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true
```

`EnableCompressionInSingleFile=true` は csproj に既定化しています。  
実測出力サイズ: 約 70.96MB（self-contained, single-file, compression 有効）。  
compression 無効時は約 162.53MB でした。  
publish 済み exe で `--version` / `--help` / 実ダウンロード / トレイ起動の動作確認済み。

## リリース（CI）

`v*` タグを push すると、GitHub Actions（`.github/workflows/release.yml`）が自動でビルドと同梱を行います。

```powershell
git tag v0.11.1
git push origin v0.11.1
```

CI の処理内容:

1. タグからバージョンを取得し、`VersionInfo.cs` の `AppVersion` と exe のバージョンに反映
2. `win-x64` / self-contained / single-file で publish
3. `YtbDownloader.exe`、`start-tray.bat`、`config.example.toml`、`README.md` を zip に同梱
4. Inno Setup でインストーラ（`installer/YtbDownloader.iss`）をビルド
5. zip とインストーラ両方の SHA-256 チェックサムを生成
6. GitHub Release を作成し、zip・インストーラとチェックサムを添付

- 成果物: `YtbDownloader-vX.Y.Z-win-x64.zip`（ポータブル版）と `YtbDownloader-vX.Y.Z-win-x64-Setup.exe`（インストーラ版）
- ハイフン付きタグ（例: `v0.11.1-beta.1`）は prerelease として公開
- `yt-dlp` / `ffmpeg` は同梱しません。PATH 上に置くか、`config.toml` の `yt_dlp_location` / `ffmpeg_location` で指定してください
- zip 内の `start-tray.bat` は同じ階層の `YtbDownloader.exe` を起動します

### インストーラ版について

- インストール先は `%LOCALAPPDATA%\Programs\YtbDownloader`（ユーザー単位、管理者権限不要）。`config.toml` が exe と同じ場所にあり書き込みできる必要があるため、Program Files には入れません
- スタートメニューに `--tray` 付きショートカットを作成します。デスクトップショートカットと Windows 起動時の自動起動（HKCU の Run 登録）は、インストール時のオプション（既定オフ）です
- 初回インストール時のみ `config.example.toml` から `config.toml` を作成します。アップグレードで既存の `config.toml` は上書きされず、アンインストール時にも残ります
- インストーラは未署名のため、初回実行時に Windows SmartScreen の警告が出る場合があります

ローカルでインストーラだけビルドする場合（Inno Setup 6 が必要）:

```powershell
# publish 成果物を dist\stage に揃えてから
ISCC.exe /DAppVersion=0.11.1 installer\YtbDownloader.iss
# -> dist\YtbDownloader-v0.11.1-win-x64-Setup.exe
```

## ログ

`log_dir` に同じ実行セッションの `.log` と `.jsonl` を出力します。`.log` は人間向け、`.jsonl` は1行1イベントの構造化ログです。JSONL の各レコードには `timestamp`（UTC）、`level`、`dl_id`、`event`、`message`、`data` を含みます。ダウンロード要求ごとに `dl_id` を発行し、トレイのタイトル先行取得とダウンロード本体を同じIDで追跡します。

イベントはダウンロードの開始／完了／失敗、メタデータ取得、ファイル命名、ジャンル照合、変換、サムネイル、タグ付けを記録します。URL内のユーザー名・パスワード等の認証情報、Authorization／Cookie系ヘッダー、および秘密キー名に一致するクエリ値・構造化データ値を、`.log` と `.jsonl` の書き込み直前にマスキングします。YouTube動画の識別・再生位置に必要な `v` / `list` / `index` / `t` は保持し、秘密パラメータ `lsig` 等は伏せます。秘密キー名は完全一致で判定し、通常の `exit_code` / `author` / `state` 等は保持します。

## スモークテスト

publish 済みの exe を起動し、一定時間クラッシュせずに動作するか確認します。

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\smoke-test.ps1
```

## 実装状況

| コンポーネント | 状態 |
|---|---|
| Queue | 実装済み（FIFO/priority/pause/resume/status、archive skip、例外継続、失敗の記録・通知、オフライン一時停止・再開） |
| Clipboard | 実装済み（YouTube URL 抽出、末尾句読点除去） |
| Core | 実装済み（yt-dlp 実行、playlist/index、部分失敗の継続、metadata-only audio 命名と隔離、メタデータ、MusicBrainz、音声ハッシュ、403 診断） |
| TrayApp + ControlWindow | 実装済み（NotifyIcon、タイトル先行取得、単動画の優先実行、件数/進捗/速度表示、index 付きスクロール一覧、yt-dlp オプション透過） |
| ToastWindow | 実装済み（自動 dismiss、実行中更新、ControlWindow 上に配置） |
| Config | 実装済み（Tomlyn による TOML 読込、パス解決、型/値検証） |
| Main/CLI | 実装済み（URL/--mode/--config/--linklist/--quarantine/--tray、env URL、アーカイブ事前スキップ、一部失敗を含む集計終了コード、トレイ起動時の yt-dlp オプション透過、オフライン時の即エラー終了） |

## 使い方

```powershell
# 単体ダウンロード
.\YtbDownloader.exe "https://www.youtube.com/watch?v=..." --mode audio

# リンクリスト
.\YtbDownloader.exe --linklist links.json

# トレイアプリ（URL/--linklist なしで起動）
.\YtbDownloader.exe
```

トレイ起動用バッチもあります（`scripts\start-tray.bat`）。コンソールを開いたままにせず起動します。

```powershell
.\scripts\start-tray.bat
.\scripts\start-tray.bat PATH\config.toml   # 設定ファイルを明示指定する場合
```

### 音声ファイルの命名と隔離

audio モードでは、`track` と `artist` のメタデータが両方取得できた場合だけ
`曲名 (feat. ○○) (○○Remix) - アーティスト` の規則で自動命名し、通常の保存先へ入れます。
原タイトルや uploader から曲名・アーティストを推測することはありません。

どちらかが欠けた場合は隔離し、同じ場所に
`<video_id>.<item_id>.json` 形式の manifest を保存します。隔離先は、単曲ダウンロードでは
`download_dir/_needs_review/`、プレイリスト／アルバムとしてダウンロードした場合は
そのリストフォルダ内の `_needs_review/` サブフォルダです（手動隔離はトップレベル）。
manifest には `dl_id`、
`video_id`、`source_url`、原タイトル、uploader、取得できた `track` / `artist`、
理由コード（`metadata_missing_track` / `metadata_missing_artist` 等）、現在の相対パス、
プレイリスト情報、音声ストリームハッシュ（記録設定が有効な場合）を記録します。
隔離はダウンロード失敗ではないため、通常の成功として扱います。download archive にも
記録されるため、隔離ファイルや manifest を削除しても自動では再ダウンロードされません。

誤って通常保存先へ入ったファイルは、手動で隔離できます。

```powershell
.\YtbDownloader.exe --quarantine "downloads\対象ファイル.mp3"
```

手動隔離でも manifest を作成します。手動隔離では字幕やサムネイル等の
サイドカーファイルは自動では一緒に移動しません。ダウンロード時の命名隔離では、
同じ名前のサイドカーファイルも隔離先へ追随させます。
`_needs_review` を作成できない場合は、通常保存先へ残さず
`_needs_review_failed/` へ退避し、manifest の `current_file` に実際の場所を記録します。

### ジャンル

`genre_lookup = true` の場合、MusicBrainz でジャンルを照合します。命名が確定した曲は
`track` / `artist` で照合し、確定していない曲（隔離対象）は原タイトルと正規化した
uploader で照合します。タイトルから曲名・アーティストを推測して命名することはしません。
取得できた場合だけジャンルタグへ入れ、取得できない場合や照合に失敗した場合は空欄にします。
`Music` のようなカテゴリ名はジャンルとして入れません。yt-dlp がカテゴリから埋めた
`Music` も、後処理で明示的に消し、最終ファイルの実タグを ffprobe で検証します。
残存が見つかった曲は隔離して通常保存先へ置きません。照合条件・結果・理由コード
（`genre_not_found` / `genre_lookup_failed` / `artist_unknown` / `genre_residual`）は
ログへ記録し、隔離 manifest にはジャンルの出所と録音IDも記録します。

`quarantine_genre_not_found = true` にすると、ジャンルを取得できなかった曲
（`genre_not_found` と照合失敗の `genre_lookup_failed` の両方）を
`_needs_review/` へ隔離し、manifest を保存します。既定は `false` で、命名が確定した曲は
ジャンル空欄のまま通常保存先へ入ります。`embed_metadata = false` の場合はタグを
書かないためジャンル照合自体を行わず、この設定でも隔離しません。
`genre_lookup = false` の場合も隔離しません。ただし、yt-dlp が埋めた `Music` の
クリアに失敗した場合や、ffprobe 検証でカテゴリ名の残存が見つかった場合は、
設定によらず隔離して通常保存先へ残しません。

### トレイのキュー

- キューに追加すると、ダウンロードとは別にタイトルを先行取得し、タイトルで表示します。
- プレイリストと単動画を区別し、待機中の単動画はプレイリストより先に処理します（実行中の項目は完了してから切り替わります）。
- 実行中項目の進捗率・速度・ETA と、完了/待ち件数を表示します。
- キュー一覧は index 付きでスクロールできるため、大量に積んでも見やすくなっています。
- `tray_issues.txt` には失敗・曲名不明・ジャンル不明を記録します。MusicBrainz の `Music` はジャンルとして意味を成さないため、ジャンル不明として記録します。
- ダウンロードに失敗したときは、トレイにトーストで通知します（一部失敗も含む）。

### ダウンロード失敗時の動作

- プレイリスト・アルバム・リンクリストでは、一部の曲が取得できなくても
  取得できた曲だけを保存し、残りの処理を続けます。
- 失敗した曲はログに記録します。トレイ実行中は `tray_issues.txt` の
  「[1] ダウンロード失敗」にも記録し、トーストで通知します。
- `--download-archive` により、失敗した曲は次回の実行で自動的に再試行されます。
- リンクリスト実行時の終了コードは、1件でも失敗または一部失敗があれば 1 です。

### オフライン時の一時停止・再開

- トレイのキューは、インターネット切断時に処理を一時停止し、再接続後に自動で続行します。
  切断の検知は OS の接続状態と、yt-dlp のネットワーク系エラー（名前解決失敗、
  接続タイムアウト／リセット、ネットワーク到達不能等）の両方から行います。
  403・404・非公開動画・年齢制限などの非ネットワーク系エラーはオフライン扱いにしません。
- 切断時、実行中の yt-dlp は中断します。途中ファイルは残し、再開時は `--continue` で
  途中から続行します。中断したタスクはキューの先頭に戻します。タイトルの先行取得も
  オフライン中は失敗扱いにせず、再接続後に再試行します。ログに `network.offline` と
  `queue.paused_offline` を、再接続時に `network.online` を記録します。
  トレイのツールチップと管理ウィンドウにも `[オフライン]` と表示します。
- `offline_pause = false` にすると、トレイでもオフライン時に待機せず、その場で失敗として扱います。
  再接続の検知間隔は `connectivity_check_interval_seconds`（既定 10 秒）で変えられます。
- CLI（単発 URL／リンクリスト）は待機せず、切断時にエラー終了します。開始時にオフラインの場合も
  即エラー終了します。実行中の切断では、その時点で中断して「オフラインのため中断しました」旨を
  ログと標準エラーに出します。リンクリストの場合は残りの項目を処理しません。
  終了コードは他のダウンロード失敗と同じ 1 です（2 は引数・設定エラー用）。

### トレイ入力のオプション

入力形式は `<YouTube URL> [--mode audio|video|--audio|--video] [--yt-dlp options]` です。
`--mode` / `--audio` / `--video` 以外のオプション（`--list-formats` や `--proxy URL` など）は
yt-dlp へそのまま渡されます。起動時に渡した未知の long option も、トレイの全タスクに適用されます。
なお、出力先やアーカイブなど内部で使用するオプションは上書きされないよう除外されます。

```powershell
.\YtbDownloader.exe --tray --proxy http://proxy.example:8080
```

クリップボードの内容(トレイ左クリック)に yt-dlp オプションが含まれる場合は、内容を表示して確認してから実行します。入力欄からの指定は確認なしで実行します。

`watch?v=...&list=...` のように index のない URL は、その動画1本だけをダウンロードします。プレイリスト全体が必要な場合は、`playlist?list=...` の URL を使うか、トレイ入力で `--yes-playlist` を指定してください。

`config.toml` がない場合は、初回起動時に実行ファイルと同じディレクトリへ自動作成します。
`config.toml` は実行ファイルと同じディレクトリに置きます。`--config` で明示指定も可能です。
`yt-dlp` と `ffmpeg` は PATH 上、または `yt_dlp_location` / `ffmpeg_location` で指定します。

## ドキュメント

- [MIGRATION_PLAN.md](./MIGRATION_PLAN.md)
