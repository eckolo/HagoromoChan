# モーション単発確認

Windows の開発用コマンドです。指定のモーションを実際の描画で一度再生し、確認窓を閉じます。通常の羽衣ちゃんの画面・設定・履歴・通信は変更しません。途中で閉じるには Esc を押します。

```powershell
./scripts/Preview-Motion.ps1 -Motion blink
```

時間の引数を両方省略すると、前後とも既定の静止1秒です。時間を個別に指定する場合は、指定した側だけを待ち、指定しなかった側は待ちません。指定範囲は1〜10,000ミリ秒です。前後とも待たない場合は `-NoPadding` を使います。0を指定する必要はありません。

```powershell
./scripts/Preview-Motion.ps1 -Motion blink -BeforeMs 1500 -AfterMs 500
./scripts/Preview-Motion.ps1 -Motion blink -BeforeMs 1500
./scripts/Preview-Motion.ps1 -Motion blink -NoPadding
```

## モーション一覧

| 英語名（`-Motion`） | 日本語名 | 用途 |
| --- | --- | --- |
| `blink` | 瞬き | 通常立ち絵を固定した目元の単発プレビュー |
| `glance-left` | 左を見る | 既存素材で左へ視線を向ける見え方の確認 |
| `glance-right` | 右を見る | 既存素材で右へ視線を向ける見え方の確認 |
| `head-tilt` | 小さな首かしげ | 既存の右向き首かしげを単独で確認 |

このコマンドは個別の見え方を確認するものです。通常待機の抽選・頻度・条件は、このコマンドでは確認しません。タイミングと見え方の評価には実際のWindows画面を使用してください。
