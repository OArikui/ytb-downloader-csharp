# v0.12.0

YouTube の bot 判定（`Sign in to confirm you're not a bot`）対策の塊。
2026-12-15 に短時間でプレイリスト3本（約150曲）を回し、128曲が bot 判定で
失敗した件への対応。

## 追加

- **sleep 既定**: yt-dlp の `-t sleep` プリセットを既定値にした
  （リクエスト間隔 0.75 秒、曲間 10〜20 秒ランダム、字幕 5 秒）。
  `sleep_requests_seconds` / `sleep_interval_seconds` /
  `max_sleep_interval_seconds` / `sleep_subtitles_seconds` で項目別に変更・
  0 で無効化できる。トレイ入力等で sleep 系オプションを明示指定した場合は
  そちらが項目単位で優先される。
- **bot 判定停止**: bot 判定を検出した時点で yt-dlp を即時停止し、取得済み分は
  部分成功として保存、トレイキューは `bot_cooldown_minutes`（既定 60 分、
  0 で手動再開のみ）冷却して自動再開する。トレイに
  「bot判定・冷却中 HH:mmまで」と表示。CLI は待機せず exit 1。
  判定後に残りを叩き続けることはもうない。
- **portable 設定**: `config.toml` の `[portable]` セクション
  （`deno_path` / `bgutil_server_home` / `plugin_dir`、相対パスは
  config.toml 基準）で、deno・bgutil PO token provider・yt-dlp plugin を
  アプリ配下に置いたまま yt-dlp の全呼び出しに渡せる。
  `%APPDATA%`・`%USERPROFILE%`・PATH には触らない。
  セクションが無い既存 config では従来動作。
- **インストーラに deno + bgutil 同梱**: インストーラ版は deno v2.9.9 と
  bgutil-ytdlp-pot-provider 2.0.2 を同梱し、インストール先配下
  （`deno.exe`、`plugins\`、`bgutil-ytdlp-pot-provider\server\`）へ配置する。
  初回インストール時は `config.toml` 末尾に `[portable]` セクションを追記する。
  既存の `config.toml` は上書き・自動編集しないので、アップグレード時は
  `[portable]` セクションを手で追記すること（書式は `config.example.toml` 参照）。
  zip 版は軽量版として同梱しない（deno だけで 101MB あるため）。
  zip 版で使う場合は `scripts/stage-portable.ps1` で取得して配置する。
  PO token は正規クライアント証明であり、bot 判定の回避を保証しない。
  なお yt-dlp は 2025.05.22 以上が必要（bgutil の要件）。
- **cookies**: v0.11.1 で接続済みの `cookies` 設定について、説明を実態
  （一時コピー使用・存在しないファイルは警告して不使用）に合わせた。
  設定が空なら従来通り匿名。

## 検証済み（ASTRO-PC、2026-12-15〜16）

- Release ビルド警告 0・エラー 0、回帰テスト 2 種 ALL PASS
- fake yt-dlp ハーネス 95 assert + cookie 回帰 53 + token 8、全通過
- 実 yt-dlp 2026.12.12 + deno 2.9.9 + bgutil 2.0.2 portable 配置で
  単体実ダウンロード成功、PO token 生成到達、JS runtime 警告なし
- 小プレイリスト実検証で実 bot 判定が発生し、即停止 + CLI exit 1 を実機確認

## 未確認

- ITOMAGOI 実機（配置・単体確認）は未実施。
- トレイ GUI 目視（アイコン / 右クリック / 終了メニュー）は未検証。
- 実プレイリストでの sleep 曲間隔は bot 判定で到達せず未実証
  （argv とキュー間隔は fake で実証）。
- 実 cookie での bot 判定回避は未実証。cookie 運用自体はアカウント BAN 懸念で
  後回し（メインアカウントは使わない方針）。
- PO token がフラグ状態の IP で bot 判定を回避できるかは未確認。

## 資産

- `YtbDownloader-v0.12.0-win-x64.zip`（ポータブル版、deno/bgutil 非同梱）
- `YtbDownloader-v0.12.0-win-x64-Setup.exe`（インストーラ版、deno/bgutil 同梱）
- 各 `.sha256` チェックサム
