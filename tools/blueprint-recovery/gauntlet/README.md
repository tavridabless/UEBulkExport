# Shipping runtime probe for Gauntlet

Use a Win64 Shipping build cooked in PAK or IoStore mode. Its startup map should contain an instance of the Blueprint class you want to verify. Run this once per archive format with Unreal Engine 5.8 and an extracted [UE4SS distribution with UE 5.8 support](https://github.com/UE4SS-RE/RE-UE4SS/releases).

```powershell
.\Run-ShippingProbe.ps1 -EngineDirectory 'C:\UE_5.8\Engine' `
  -Project 'C:\Probe\ExportProbe.uproject' -ShippingBuild 'C:\Packaged\Windows' `
  -Ue4ssDirectory 'C:\Tools\UE4SS' -ActorClass 'BP_Probe_C' -LevelObject '/Game/ProbeMap.ProbeMap'
```

For a C++ project, point `-RuntimeDirectory` at the game's Shipping executable directory relative to the build root, for example `ExportProbe/Binaries/Win64`. The script instruments a temporary copy of the build and prints the location of the Gauntlet logs and `runtime-report.txt`.

The test passes when the Shipping client reports a live instance of the expected Blueprint belonging to the specified loaded level. The Gauntlet node verifies the report against a new run token and then shuts down the client. This works with Shipping builds that omit Unreal's initialization log.

## Проверка Shipping-сборки через Gauntlet

Укажите упакованную Win64 Shipping-сборку, каталог `Engine` из UE 5.8 и распакованный UE4SS с поддержкой 5.8. В стартовой карте должен быть размещён экземпляр проверяемого Blueprint. Запустите команду выше отдельно для PAK и IoStore.

В C++-проекте через `-RuntimeDirectory` можно указать каталог Shipping-исполняемого файла, например `ExportProbe/Binaries/Win64`. Скрипт работает с временной копией сборки и выводит путь к журналам и отчёту `runtime-report.txt`. Gauntlet засчитывает проверку после того, как работающий клиент находит экземпляр Blueprint в указанной карте.
