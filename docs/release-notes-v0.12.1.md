# v0.12.1

トレイが無言で消える事象の調査可能化。2026-12-17〜18 にトレイが
消えていた件は、アプリのクラッシュではなく、スケジュールタスク手動作成時の
既定値（`StopIfGoingOnBatteries=true` 等）により AC→バッテリー遷移で
タスクごと停止されていたことが原因だった。ただしアプリ側に終了ログがなく、
消えた時刻も理由も追えなかったため、ライフサイクルをログに残すようにした。

## 追加

- **ライフサイクルログ**: 起動ログに pid/session を追加。多重起動は
  `tray.duplicate_instance` で明示（終了コード 0 は維持）。終了時に
  終了コード＋稼働時間（`tray.exited`）、Quit 操作（キュー件数付き）、
  セッション終了の理由（`tray.session_ending`）を記録する。
- **未処理例外の記録**: Dispatcher / AppDomain / UnobservedTask の
  未処理例外をログに記録する。Dispatcher は記録後に従来通り落とす
  （握りつぶして延命しない）。UnobservedTask は記録のみで継続する。
- **前回異常終了の検出**: 状態ファイル `tray-state-<configハッシュ>.json`
  に 5 分ハートビートと正常終了マーカーを書く。次回起動時に前回が
  正常終了していなければ、最終生存時刻付きで
  `tray.previous_unclean_exit` を警告する。タスクスケジューラ停止や
  電源断でも、次回起動時に消えた時刻の目安が分かる。
- **README**: スケジュールタスク経由で自動起動する場合の必須設定
  （`StopIfGoingOnBatteries=false` / `DisallowStartIfOnBatteries=false` /
  `ExecutionTimeLimit=PT0S`、設定用 PowerShell）、自動起動の一本化、
  無言で消えた場合の確認先を明記した。

## 検証済み（ASTRO-PC、2026-12-18）

- ビルド警告 0・エラー 0、回帰テスト ALL PASS（状態ファイルの新規
  チェック 8 件含む）
- トレイ実機: 起動 pid/session、多重起動 Warn、強制終了→再起動で
  前回異常終了 Warn（最終生存時刻付き）、正常終了で
  `clean_exit: true` になり再起動時に Warn が出ないことを確認
- Quit ボタン（UIA Invoke 代替）、未処理例外 3 種（注入テストコピー）、
  `WM_QUERYENDSESSION` 送信によるセッション終了記録を確認
- sleep / bot 冷却の config オプションが yt-dlp 引数とキュー停止に
  反映されることを確認（偽 yt-dlp 使用、効果の証明ではない）

## 未確認

- 実マウス右クリックでのトレイメニュー操作、実ログオフでの
  セッション終了記録は未実施。
- ITOMAGOI への配置は未実施。

## 資産

- `YtbDownloader-v0.12.1-win-x64.zip`（ポータブル版、deno/bgutil 非同梱）
- `YtbDownloader-v0.12.1-win-x64-Setup.exe`（インストーラ版、deno/bgutil 同梱）
- 各 `.sha256` チェックサム
