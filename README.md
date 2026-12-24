# BetterTablet

**osu! 專用的低延遲繪圖板驅動（Windows）**：直接讀板子、自己算游標，不經過 OpenTabletDriver 的常駐程式。
支援 OpenTabletDriver 資料庫裡的三百多款板子，會依**你的板子與你的電腦**自動最佳化。

*A low-latency tablet driver for osu! on Windows. It reads the tablet directly and supports the hundreds of tablets in OpenTabletDriver's database. Settings are auto-tuned per tablet and per PC from measurements.*

---

## 特色

**自動偵測板子**
- 用 OpenTabletDriver 的板子資料庫：三百多款 Wacom、Huion、XP-Pen、Gaomon… 插上就認得。
- 偵測規則與 OTD 一致：VID/PID、回報長度、裝置字串、介面編號。
- 板子掉回滑鼠模式時（睡眠喚醒、USB 重置），會自動重新初始化。
- 偵測到其他板子驅動（OpenTabletDriver、Wacom／XP-Pen／Huion／Gaomon 官方驅動、Hawku TabletDriver）在執行時會警告，避免兩個驅動搶游標。

**每塊板子一份設定，換板子自動切換**
- 範圍、手感、按鍵都是每塊板子各自一份。
- 從舊版或 OpenTabletDriver 匯入的設定會保留。

**依實測自動最佳化**（不是一組寫死的數字）
- **回報率**：取樣時鐘直接量出板子真正的回報週期。
- **感測雜訊**：平常使用時，筆幾乎不動的片段就拿來量雜訊，不用校正步驟。
- **靈敏度**：目前範圍與螢幕換算出「板子 1 mm = 幾個像素」。
- 用這三個數字，**實際跑一次濾波器的模擬**，挑出「筆不動時游標晃動 ≤ 0.25 px」之下最輕（延遲最低）的平滑；預測量則依回報週期換算。
- 「原始／穩定／平衡／極速」四個手感也是針對你的板子算出來的，而且會跟著實測與範圍自動更新；在進階設定手動調整後變成「自訂」。

**依電腦配置最佳化**
- **混合架構 CPU**（Intel 12 代以後的 P 核／E 核）：輸入執行緒優先跑在 P 核，並停用 Windows 的省電節流（EcoQoS）。
- **計時器**：0.5 ms 級高精度計時器；不支援時自動降到 500 Hz 輸出。
- **電池／電源模式**：提醒「用電池」「不是最佳效能」這類會讓延遲變高的狀態。
- **多螢幕**：每種螢幕配置（接外接螢幕、只用筆電、投影…）各自記住對應的螢幕。螢幕不見了就改對應到主螢幕。

**簡潔的介面**
- 一頁看完、不用捲動：主畫面只有螢幕與範圍、手感、筆與按鍵；參數、實測數據與檢查清單放在「進階設定」。
- 範圍可以拖曳（吸附板子邊緣與中央）、拖四角縮放、用方向鍵微調，調壞了按「復原」或 Ctrl+Z。
- 只有真的會出錯的項目（例如 osu! 設定錯誤、其他驅動在搶板子）才會在上方顯示紅色提示。

**省記憶體**
- 縮在系統匣時，工作管理員只顯示約 5 MB。啟動完成後（筆不在板子上時）會把啟動過程用完的記憶體一次還給 Windows。
- 設定視窗關閉後，會在筆離開板子時換成全新的背景程序，把介面用過的記憶體整個還回去（不會打斷正在用的筆）。
- 背景程序不載入繪圖相關元件：WPF 繪圖引擎與影像解碼等打開視窗才載入，系統匣圖示直接用 Windows API。
- 用過的板子會記在快取裡，之後啟動不必載入整個板子資料庫（也更快連上板子）。
- 介面用 CPU 繪製，顯示卡驅動不會為它配置大量記憶體（視窗開著時約 85 MB，硬體加速約 165 MB）；即時預覽只重畫筆跡那一小塊。
- 開機自動啟動時直接縮在系統匣，完全不建立視窗。

**Discord 狀態**（選用）
- 勾選「在 Discord 狀態顯示板子與正在打的歌」後，Discord 會顯示「正在玩 BetterTablet」、板子型號，以及 osu! 正在打的歌與難度（從 osu! 視窗標題得知，不讀取 osu! 的記憶體）。只透過本機的 Discord 程式設定，不碰 osu!。

**osu! 設定檢查**
- 檢查靈敏度 1.0x、「絕對輸入對應到 osu! 視窗」、幀數上限、全螢幕、osu! 所在的螢幕。
- 一鍵修正：會先備份設定檔，而且只在 osu! 關閉時才修改。

**延遲管線**
- Win32 直接讀 HID，輸入佇列縮到 2 筆，永遠拿最新的一筆。
- 取樣時鐘：從抖動的 USB 到達時間還原板子真正的取樣時刻。
- One Euro 防抖，**扣掉實測雜訊造成的假速度**：靜止更穩，移動時延遲一樣低。
- 動態預測：急停時煞車、彎道時轉彎，減少衝過頭。
- 1000 Hz 升頻，對齊板子自己的取樣相位；回報遲到時停住，不亂猜。
- 每筆回報只呼叫一次 `SendInput`（移動加按鍵）。
- 執行緒優先權：只提高輸入執行緒（MMCSS「Games」等級）；介面與背景工作維持一般優先，不跟 osu! 搶 CPU。
- 不會有阻塞式 GC（SustainedLowLatency + 背景 GC）。
- 程式出錯或結束時，會放開所有按住的滑鼠鍵和鍵盤鍵，不會卡鍵。

---

## 系統需求

- Windows 10 1803 以上或 Windows 11（x64）
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)（或更新版本）。沒裝的話，第一次開啟時 Windows 會提示下載。
- **不能跟其他板子驅動同時讀板子**。偵測到 OpenTabletDriver 會提示你一鍵關閉；Wacom 等官方驅動會在上方紅色提示裡警告。

## 使用方式

1. 執行 `BetterTablet.exe`。如果之前用過 OpenTabletDriver，範圍設定會自動匯入。
2. 在「螢幕與範圍」點 osu! 所在的螢幕，再拖曳出你的範圍。
3. 上方出現紅色提示時，按「一鍵修正」。
4. 選一個手感（推薦「平衡」）。筆在板子上用幾秒，就會依實測的回報率與雜訊自動調整。
5. 關掉視窗，驅動會在系統匣繼續執行。再開一次 `BetterTablet.exe` 或點系統匣圖示，就能叫出設定視窗。

設定檔與記錄檔在 `%APPDATA%\BetterTablet\`（`settings.json`、`log.txt`；`tablets.json` 是用過的板子的快取，刪掉也沒關係）。

## 模擬數據

以下數字來自 `src/BetterTablet.Bench`。它模擬板子取樣、USB 1 ms 輪詢、系統排程抖動與偶發延遲尖峰，而**不是在實機上量的**。它的用途是在不同演算法之間做公平比較。

**新舊演算法**（133 Hz，預測 3 ms，3 個亂數種子平均）：

| 情境 | 舊版（OTD 外掛） | 新版 |
|---|---|---|
| 快速圓形 stream 平均誤差 | 0.546 mm | **0.399 mm** |
| 快速圓形 P95 誤差 | 0.951 mm | **0.585 mm** |
| 快速圓形 顆粒感 | 480 µm | **238 µm** |
| 來回跳點 衝過頭 | 1.50 mm | **0.48 mm** |
| 慢速精準圓 平均誤差 | **0.040 mm** | 0.044 mm |

**自動最佳化與固定預設**（不同回報率、不同雜訊的板子）：

- 筆不動時的游標晃動：
  - 固定預設會隨板子變動，從 0.18 px 到 0.80 px。
  - 自動「平衡」穩定在 0.23–0.25 px。
- 「極速」預設是模擬中的最佳預測量，約為總延遲的 90–99%。以 133 Hz 為例：
  - 快速圓形誤差從 1.06 mm 降到 0.19 mm。
  - 跳點衝過頭多 0.15 mm。

## 從原始碼建置

需要 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 或更新版本。

```powershell
# 自我測試：板子資料庫、解析器、濾波器、雜訊量測、自動最佳化、設定檔
dotnet run -c Release --project src/BetterTablet.Bench -- test

# 完整模擬比較
dotnet run -c Release --project src/BetterTablet.Bench

# 看板子送出的原始回報（可以和正在執行的驅動同時讀，方便回報新板子的問題）
dotnet run -c Release --project src/BetterTablet.Bench -- dump 5

# 建置可執行檔
dotnet publish src/BetterTablet -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:PublishReadyToRun=true -o publish
```

### 程式結構

| 路徑 | 內容 |
|---|---|
| `src/BetterTablet/Core/LowLatencyCore.cs` | 純數學濾波核心：取樣時鐘、One Euro、動態預測、升頻 |
| `src/BetterTablet/Core/AutoTune.cs` / `NoiseMeter.cs` | 自動最佳化與雜訊量測 |
| `src/BetterTablet/Core/TabletDetector.cs` / `TabletCache.cs` / `TabletDevice.cs` / `Hid.cs` | 偵測（OTD 資料庫＋用過的板子快取）與低延遲 HID 讀取 |
| `src/BetterTablet/Core/Engine.cs` | 讀取執行緒、升頻執行緒、範圍對應、`SendInput` |
| `src/BetterTablet/Core/Native.cs` | Win32：輸入、計時器、MMCSS、CPU 拓撲、電源、螢幕 |
| `src/BetterTablet/UI/AppHost.cs` / `TrayIcon.cs` | 常駐部分：驅動、設定與自動調整、系統匣（原生 Win32，視窗關著也在跑） |
| `src/BetterTablet/UI/` | WPF 設定視窗（需要時才建立，關閉後整個釋放） |
| `src/BetterTablet.Bench/` | 自我測試與模擬 |

## 授權

BetterTablet 本身以 [MIT 授權](LICENSE)釋出：可以自由使用、修改與轉發，只要保留著作權與授權聲明。

## 第三方元件

板子資料庫與回報解析器來自 [OpenTabletDriver](https://github.com/OpenTabletDriver/OpenTabletDriver)（LGPL-3.0-or-later）。它以獨立、可替換的 DLL 隨附，詳見 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。

BetterTablet 與 ppy（osu!）、Wacom 或 OpenTabletDriver 專案沒有任何關係。
