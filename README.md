# LivePilot

声や文字で頼むと、Claude がパソコンの画面を見ながらマウスとキーボードをその場で動かす常駐アプリです。Mac（メニューバー）と Windows（タスクトレイ）で使えます。
OpenAI の Skydive と同じ使い心地を、Claude の API で目指しています。

## しくみ

| やりたいこと | LivePilot のやり方 |
|---|---|
| 画面を撮っては考える、をやめる | 画面を止めずに取り込み続け（既定 5 コマ/秒）、最新のコマを常に手元に持つ。操作のあとは、画面の変化が収まった瞬間のコマを自動で Claude に渡す |
| 言い終わる前に動き出す | 話している途中の文字起こし（OS の音声認識）を見て、0.25 秒止まったら先に Claude へ投げる（先読み）。0.7 秒止まったら言い終わりと見なし、先読みと同じ文ならできあがっている操作をすぐ実行する。続きを話したら先読みは捨ててやり直す |
| 返事を待たない | 返事をストリームで受け、操作が 1 つ届くたびに残りを待たずに実行する |
| 人が優先 | マウスを動かす、Esc を 2 回押す、「ストップ」と言う、のどれでもすぐ止まる |
| 危ない操作の前に確かめる | 送信・投稿・購入・削除などの前に、確認の窓を出す |

Claude の API には映像や音声をそのまま流し込む入口が無いので、Claude に届くのは「その瞬間のコマ（画像）」と「文字起こし」です。
取り込みと聞き取りをパソコンの中で流しっぱなしにすることで、待ち時間を削っています。

## 使い方（Mac）

```bash
./scripts/build-app.sh          # build/LivePilot.app ができる
open build/LivePilot.app
```

初回に次の許可を求められます（システム設定 > プライバシーとセキュリティ）。許可したあとは起動し直してください。

- 画面収録（画面を見るため）
- アクセシビリティ（マウスとキーボードを動かすため）
- マイク・音声認識（聞き取りを始めたとき）

## 使い方（Windows）

PowerShell（ターミナル）に次の 1 行を貼り付けます。管理者権限も .NET のインストールも要りません。

```powershell
irm https://raw.githubusercontent.com/kazuya83/LivePilot/main/install.ps1 | iex
```

`%LOCALAPPDATA%\Programs\LivePilot` に入り、スタートメニューとデスクトップにショートカットができて、そのまま起動します。Windows 10（2004 以降）か 11 が必要です。ARM 版の Windows には ARM 用が入ります。

| やりたいこと | コマンド |
|---|---|
| 新しい版に入れ替える | 同じ 1 行をもう一度実行する |
| 版を指定して入れる | `$env:LIVEPILOT_VERSION = "0.1.0"; irm https://raw.githubusercontent.com/kazuya83/LivePilot/main/install.ps1 \| iex` |
| アンインストールする | `$env:LIVEPILOT_UNINSTALL = "1"; irm https://raw.githubusercontent.com/kazuya83/LivePilot/main/install.ps1 \| iex` |

初めて起動するとき、Windows が「PC が保護されました」と出すことがあります（署名していないため）。「詳細情報」→「実行」で進めます。

声で使うには、Windows の設定を確かめてください。

- 設定 > プライバシーとセキュリティ > 音声認識 > 「オンライン音声認識」をオン
- 設定 > プライバシーとセキュリティ > マイク > デスクトップ アプリのマイク利用を許可
- 設定 > 時刻と言語 > 言語と地域 > 日本語に「音声認識」が入っている

管理者として動いているアプリ（タスクマネージャーなど）は、LivePilot からは操作できません（Windows の決まり）。

## 共通の操作

### Claude へのつなぎ方

どちらか片方があれば使えます。メニューの「つなぎ方」で選べます（既定は「自動」）。

| つなぎ方 | 必要なもの | 料金 |
|---|---|---|
| Claude Code | このパソコンに [Claude Code](https://claude.com/claude-code) が入っていて、ログイン済みであること | Claude の契約プラン（Pro / Max など）の利用枠を使う |
| API キー | Anthropic の API キー。メニューの「API キーを設定…」で入れる（Mac はキーチェーン、Windows は暗号化して保存） | 使った分だけの従量課金 |

「自動」は、API キーが入っていれば API、無ければ Claude Code を使います。

Claude Code でつなぐときは、`claude` コマンドを「道具なし・会話だけ」で裏で動かし、画面の画像を渡して、操作を 1 行ずつの JSON で返してもらいます。ファイルを触る・コマンドを動かすといった Claude Code の機能は外してあり、パソコンを操作するのは LivePilot だけです。起動の待ち時間を無くすため、次の指示用の `claude` を 1 つ先に立ち上げています。


| 操作 | Mac | Windows |
|---|---|---|
| 聞き取りを始める・止める | ⌃⌥⌘Space、またはメニューバーの ◎ | Ctrl+Alt+Space、またはタスクトレイのアイコン |
| 文字で指示する | メニューの「文字で指示する…」 | 同じ |
| 止める | マウスを動かす / Esc を 2 回 / 「ストップ」と言う | 同じ |

## 設定

メニューから: モデル（既定は Claude Opus 5.5）、高速モード（Opus 5.5 のみ・料金 2 倍）、返事の読み上げ。

細かい値は、Mac では `defaults write dev.livepilot.app <キー> <値>`、Windows では `%APPDATA%\LivePilot\settings.json`（キーは先頭が大文字。例: `CommitAfter`）で変えられます。

| キー | 既定 | 意味 |
|---|---|---|
| `speculateAfter` | 0.25 | 文字起こしがこの秒数止まったら先読みを始める |
| `commitAfter` | 0.7 | この秒数止まったら言い終わりと見なす（短くすると速いが、言いよどみで動き出しやすい） |
| `maxLongEdge` | 1440 | Claude に送るコマの長辺（ピクセル） |
| `framesPerSecond` | 5 | 取り込む速さ |
| `effort` | low | 考える深さ（low / medium / high） |
| `locale` | ja-JP | 聞き取る言語 |
| `fallbacks` | true | 安全上の理由で断られたとき、別のモデルで続ける（API キーのときだけ） |
| `backend` | auto | つなぎ方（auto / api / claudeCode）。メニューからも選べる |
| `claudeCodePath` | （自動で探す） | `claude` コマンドの場所 |

## 気をつけること

- 画面のコマは、どちらのつなぎ方でも Anthropic に送られます。見られて困るものは閉じてから使ってください。
- API キーでつなぐと従量課金で、コマ 1 枚でおよそ 1,500 トークン前後かかります。Claude Code でつなぐと、契約プランの利用枠を使います（使いすぎると、Claude Code 側の上限に当たります）。
- 取り込むのはメインの画面だけです。
- ログは、Mac では `~/Library/Logs/LivePilot/livepilot.log`、Windows では `%LOCALAPPDATA%\LivePilot\livepilot.log` に出ます。

## Windows 版を配る（開発者向け）

Mac の上でビルドして、GitHub の Release に載せます（`brew install dotnet` と `gh` が必要）。`install.ps1` は、いちばん新しい Release の zip を取りに来ます。

```bash
./scripts/build-windows.sh       # 手元で試すだけ: build/windows-x64/LivePilot.exe
./scripts/release-windows.sh     # x64 と ARM 用をビルドして Release に載せる
```

版の番号は `windows/LivePilot.Windows/LivePilot.Windows.csproj` の `<Version>` です。新しい版を出すときは、ここを上げてから `release-windows.sh` を動かします。

## 開発

```bash
swift test                                  # Mac 版の中核ロジック
dotnet test windows/LivePilot.Core.Tests    # Windows 版の中核ロジックと、模擬サーバーを使った指示→操作の流れ
```

| 場所 | 中身 |
|---|---|
| `Sources/LivePilotCore` | Mac 版のうち、画面や音に触らない部分（Swift） |
| `Sources/LivePilot` | Mac 版のアプリ本体。`Agent.swift` が全体の流れ |
| `windows/LivePilot.Core` | Windows 版の頭脳部分（C#）。OS に触らないので Mac でもテストできる。`PilotAgent.cs` が全体の流れ、`Backend.cs` が API（公式の Anthropic SDK）、`ClaudeCodeBackend.cs` が Claude Code でのつなぎ方 |
| `windows/LivePilot.Windows` | Windows の部品（画面の取り込み・マウスとキーボード・音声認識・重ねる表示・タスクトレイ） |

Mac 版と Windows 版は同じ設計を別の言語で書いています。Claude への指示文（`Agent.swift` の `systemPrompt` と `windows/LivePilot.Core/Host.cs` の `Prompts.Windows`）、Claude Code 用の操作の書き方（`ClaudeCodeSession.swift` の `protocolText` と `ClaudeCodeBackend.cs` の `Protocol`）、先読みの決まりを変えるときは、両方を直してください。
