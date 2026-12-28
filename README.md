<p align="center">
  <img src="assets/icon-512.png" alt="FrameCam Logo" width="136" height="136" />
</p>

<h1 align="center">FrameCam 3.0</h1>

<p align="center">
  <b>Превратите любой Android-смартфон в студийную USB веб-камеру для Windows 10 / 11</b><br/>
  Нативная системная камера Windows 11 • Задержка ~65 мс • H.265 (HEVC) &amp; 4K→1080p • Живой Zoom, ISO, цветокоррекция и 3D LUT в реальном времени
</p>

<p align="center">
  <img src="https://img.shields.io/badge/Windows-10%20%2F%2011%20(x64)-0A0C12?style=flat-square&logo=windows11&logoColor=white" alt="Windows" />
  <img src="https://img.shields.io/badge/Android-12%2B%20(USB%20ADB)-0A0C12?style=flat-square&logo=android&logoColor=3DDC84" alt="Android 12+" />
  <img src="https://img.shields.io/badge/Latency-~65ms%20Direct%20Raw-0A0C12?style=flat-square" alt="Low Latency" />
  <img src="https://img.shields.io/badge/UI-Obsidian%20Liquid%20Glass-0A0C12?style=flat-square" alt="Obsidian Liquid Glass" />
  <img src="https://img.shields.io/badge/License-MIT-0A0C12?style=flat-square" alt="MIT License" />
</p>

---

## Зачем создан FrameCam?

**FrameCam** создан для того, чтобы вы могли использовать мощную камеру своего Android-смартфона вместо дорогой веб-камеры или зеркалки — **без установки сторонних APK на телефон**, без водяных знаков, без подписок и без «мыльной» картинки с задержкой в полсекунды.

Приложение работает везде, где нужна веб-камера:
- **Браузеры и видеочаты:** Opera GX, Google Chrome, Edge, веб-звонки и чат-рулетки (WebRTC).
- **Мессенджеры и созвоны:** Discord, Telegram, Zoom, Google Meet, Microsoft Teams.
- **Стриминг и запись:** OBS Studio, Streamlabs, TikTok Live Studio.

---

## Интерфейс — Obsidian Liquid Glass

### Главная панель управления и поток в реальном времени
![FrameCam — Камера](docs/screenshots/01-camera-studio.png)

### Живой Zoom, ISO / Экспозиция, Контраст и Баланс белого (прямо в эфире)
![FrameCam — Цвет и Зум](docs/screenshots/02-live-color-zoom.png)

### 10 кинофильтров и загрузка собственных `.cube` 3D LUT
![FrameCam — Фильтры и LUT](docs/screenshots/03-filters-lut.png)

---

## Как работает виртуальная камера (и почему её принимают сайты и браузеры)

Обычные виртуальные камеры (например, стандартная DirectShow-камера из OBS) часто отклоняются браузерами или сайтами видеочатов как «виртуальный источник», либо работают нестабильно в песочнице Chrome / Opera GX.

В **FrameCam** реализовано **два режима вывода**, между которыми можно переключаться в один клик:

1. **Windows 11 Media Foundation (`FrameCam`) — рекомендуется**
   - Использует собственную нативную C++ COM-библиотеку `FrameCamMF.dll` на базе системного API **`MFCreateVirtualCamera`**.
   - Камера регистрируется прямо внутри системной службы **Windows Camera Frame Server (`svchost.exe`)** — операционная система, браузеры (**Opera GX, Chrome, Edge**) и веб-сайты видят **`FrameCam`** как полноценную системную камеру Windows 11.
   - Автоматически настроены права доступа (`ALL APPLICATION PACKAGES` и Low Mandatory Integrity Label), поэтому песочницы браузеров и Discord открывают её без ошибок.
2. **DirectShow (`OBS Virtual Camera`) — резервный режим**
   - Прямая запись NV12-кадров в общую память (`OBSVirtualCamVideo`) без запуска самой программы OBS.
   - Подходит для **Windows 10** или программ, которым нужен классический DirectShow-источник.

---

## Какие оптимизации работают под капотом

Чтобы картинка была **максимально плавной, чёткой и с минимальной задержкой (~65 мс)**, в FrameCam выстроен прямой низколатентный тракт без лишних звеньев:

| Узел конвейера | Что оптимизировано | Эффект |
| :--- | :--- | :--- |
| **Передача с телефона** | Прямой `scrcpy-server` (`raw_stream=true`) через `adb reverse` TCP с `NoDelay = true` | Нет обёртки MKV, нет промежуточных пайпов и накопления буфера — видео идёт сырым битовым потоком. |
| **Декодирование** | `FFmpeg` с `-flags low_delay -fps_mode passthrough -flush_packets 1` + аппаратный **GPU D3D11VA** (с авто-fallback на 4-поточный CPU slice) | Глубина очереди декодера — всего **2 кадра (~66 мс)** без нарастающего рассинхрона со временем. |
| **Качество и резкость** | Кодек **H.265 (HEVC)** + режим суперсэмплинга **`4K → 1080p`** | Захват 4K с сенсора и аккуратное сжатие до 1080p дают заметно более высокую чёткость и чистый цвет без «лесенок». |
| **Передача в Windows 11 MF** | Тройная lock-free буферизация в RAM (`framebuf.bin`) + мгновенное межсессионное событие `Global\FrameCamMF_FrameReady` + поток `THREAD_PRIORITY_TIME_CRITICAL` | Выдача кадра в Frame Server за `< 0.3 мс`, ровный фреймпейсинг без дубликатов и микрофризов. |
| **Живые эффекты и Zoom** | Многопоточный `unsafe` NV12-процессор с предвычисленным **3D YUV LUT** (помещается в кэш CPU) | **0.00 мс** в нейтральном режиме, **0.31 мс** (ISO/WB/Контраст), **1.38 мс** (Zoom 1.8× + 3D LUT + Виньетка) на 1080p — не влияет на FPS. |
| **Окно предпросмотра** | 3-слотовый zero-allocation кольцевой буфер в нативном формате GDI+ `Format32bppPArgb` | Никаких аллокаций `Bitmap` на каждом кадре, 0 пауз сборщика мусора и честные **30 / 60 FPS** в предпросмотре. |
| **Стабильность Android** | Автоматическая временная пауза автояркости (`screen_brightness_mode`) на смартфонах без физического датчика света (например Samsung S20 FE) | Система телефона не перехватывает камеру каждые 3 секунды во время эфира; после остановки настройка сама возвращается обратно. |
| **Совместимость Android** | Автосканирование всех камер телефона (`--list-camera-sizes`) + каскадный fallback (`GPU → CPU`, `H.265 → H.264`, `4K → 1080p`) | Работает «из коробки» на большинстве смартфонов Android 12+ (Samsung, Pixel, Xiaomi/POCO/Redmi, OnePlus, Realme, Nothing, Honor и др.). |

---

## Живая цветокоррекция, Zoom и 3D LUT (прямо в эфире)

Все настройки на вкладках **«Цвет / Зум»** и **«Фильтры»** применяются мгновенно **без перезапуска камеры** и одновременно видны и в окне программы, и у собеседников:

- **Живой Zoom (`1.0×` – `4.0×`):** слайдер, **колёсико мыши прямо по видео**, перетаскивание кадра мышкой при увеличении (Pan) и **двойной клик по видео** для мгновенного сброса.
- **Свет и цвет:** **ISO / Экспозиция** (`-2.0 .. +2.0 EV`), **Яркость**, **Контраст**, **Гамма / Тени**, **Насыщенность**, **Температура (WB 3000K–8000K)**, **Оттенок (Tint)**, **Виньетка**. Двойной клик по любому ползунку возвращает его в значение по умолчанию.
- **10 встроенных кинофильтров:** `Оригинал`, `Obsidian Chrome`, `Cinema Teal`, `Warm Film`, `Cyber Neon`, `Noir B&W`, `Soft Portrait`, `Moody Dark`, `Emerald Night`, `Vintage 90s` + регулятор **интенсивности (0–100%)**.
- **Свои `.cube` 3D LUT:** можно загрузить любой профессиональный LUT-файл из DaVinci Resolve или Adobe Premiere Pro.

---

## Требования

- **ПК:** Windows 11 (x64) для нативной системной камеры `FrameCam` (или Windows 10 x64 для DirectShow-режима).
- **Телефон:** Android **12 или новее**.
- **Кабель:** качественный USB-кабель с передачей данных (USB 3.0 рекомендуется для 4K / 60 FPS).

---

## Быстрый старт

### Шаг 1 — Подготовка телефона (один раз)
1. Откройте **Настройки → О телефоне → Сведения о ПО** и нажмите **7 раз** на **«Номер сборки»** (активируется *Режим разработчика*).
2. Перейдите в **Параметры разработчика** и включите **«Отладка по USB»**.
   - *Для Xiaomi / POCO / Redmi (MIUI / HyperOS):* также включите **«Отладка по USB (Настройки безопасности)»**.
3. Подключите телефон к ПК кабелем и на экране телефона нажмите **«Разрешить»** (отметьте *«Всегда разрешать с этого компьютера»*).

### Шаг 2 — Запуск на ПК

#### Вариант A — Готовая портативная сборка (Releases)
1. Скачайте **`FrameCam-v3.0-win64.zip`** из раздела **Releases** и распакуйте в любую папку (например `C:\FrameCam`).
2. Запустите `FrameCam.exe`.
3. При первом запуске нажмите кнопку **«Драйвер»** (в правом нижнем углу) и подтвердите UAC — установится системная камера `FrameCam`.
4. Нажмите **«▶ Запустить камеру»** и выберите **`FrameCam`** в браузере, Discord или OBS.

#### Вариант B — Сборка из исходников (Visual Studio не требуется)
FrameCam собирается встроенным компилятором Windows `.NET Framework 4`:

```powershell
# 1. Скачать официальные scrcpy (adb + scrcpy-server) и FFmpeg в папку engine/
powershell -ExecutionPolicy Bypass -File scripts\setup-engine.ps1

# 2. Собрать FrameCam.exe (с вшитой иконкой)
powershell -ExecutionPolicy Bypass -File scripts\build.ps1

# 3. Запустить
.\FrameCam.exe
```

---

## Как получить честные 60 FPS на любом телефоне

- **Если телефон поддерживает 60 FPS в Camera2** (Pixel, OnePlus, часть флагманов): FrameCam сам определит `60 FPS` в списке камер — просто выберите `FPS: 60`.
- **Если производитель ограничил Camera2 до 30 FPS** (например Samsung S20 FE и многие другие модели):
  1. Выберите источник **`Экран 60 FPS (любой Android)`** и разрешение `1920x1080`.
  2. Откройте на телефоне стандартное приложение **Камера → Видео → FHD 60** и поверните смартфон горизонтально.
  3. FrameCam обрежет боковые панели интерфейса до 16:9 и передаст плавные **60 FPS**.

---

## Структура проекта

```text
FrameCam/
├── src/
│   ├── FrameCam.cs         # Основное приложение, USB-конвейер (scrcpy + FFmpeg), автоопределение камер
│   ├── VideoProcessor.cs   # Быстрый unsafe NV12-процессор: Live Zoom, ISO, WB, 3D LUT (.cube)
│   ├── LiquidGlassUI.cs    # Библиотека UI в стиле Obsidian Liquid Glass + Windows 11 DWM Dark Mode
│   ├── MfVirtualCam.cs     # Издатель в нативную виртуальную камеру Windows 11 Media Foundation
│   ├── DirectVirtualCam.cs # Резервный DirectShow-издатель (OBS Virtual Camera протокол)
│   ├── FrameCamMF.cpp      # Нативный C++ COM-источник для Windows 11 Camera Frame Server
│   └── FrameCamMF.def      # Экспорты COM DLL
├── engine/
│   └── driver/             # FrameCamMF.dll, резервные DirectShow DLL и virtualcam-install.bat
├── scripts/
│   ├── build.ps1           # Сборка FrameCam.exe встроенным компилятором Windows
│   └── setup-engine.ps1    # Автозагрузка официальных scrcpy и FFmpeg
├── assets/
│   ├── FrameCam.ico        # Мультиразмерная иконка приложения (16–256px)
│   └── icon-512.png        # Логотип в стиле Obsidian Liquid Glass
└── docs/
    └── screenshots/        # Скриншоты интерфейса
```

---

## Лицензия и сторонние компоненты

Исходный код **FrameCam** распространяется под лицензией **MIT** (см. [LICENSE](LICENSE)).

Используемые open-source компоненты:
- **[scrcpy](https://github.com/Genymobile/scrcpy)** — Apache License 2.0
- **[FFmpeg](https://ffmpeg.org/)** — LGPL / GPL
- **OBS Virtual Camera DirectShow modules** (резервный режим) — GPL-2.0-or-later
