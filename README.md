# K4-System-Duels

[![Boosty](https://img.shields.io/badge/Boosty-Support%20%2F%20%D0%9F%D0%BE%D0%B4%D0%B4%D0%B5%D1%80%D0%B6%D0%B0%D1%82%D1%8C-F15F2C?style=for-the-badge&logo=boosty&logoColor=white)](https://boosty.to/rimmerquinella)

<h3 align="center">Больше моих плагинов и более подробная информация на моем сайте</h3>
<h2 align="center"><a href="https://genesis-cs.space/menuconstructor/menumanager/plugins/">GENESIS-CS.SPACE</a></h2>
<p align="center">
  <a href="https://genesis-cs.space/menuconstructor/menumanager/plugins/"><img src="images/PMMPluginsMini.jpg" width="100%" alt="PMM MenuManager — many plugins in one place"></a><br>
  <a href="https://genesis-cs.space/menuconstructor/menumanager/plugins/"><img src="images/K4-System-Duels.jpg" width="100%" alt="K4-System-Duels for CS2"></a>
</p>

[English](#english) · [Русский](#русский) · [Installation / Установка](INSTALL.md) · [0.1.1](CHANGELOG.md#011)


## English

**K4-System-Duels 0.1.1** by **Rimmer** adds 1v1 arenas to Counter-Strike 2. Dead players and spectators can duel while the round continues. The last two opponents alive can challenge each other with five knife strikes against a wall before the bomb is planted.

- Open `!d` to invite a player, check the leaderboard or inspect a past duel. Accept with `!dy` or decline with `!dn`.
- Pick one of 13 weapons, a loadout and a mode — Classic, Headshots only, 1 HP or No scope. The challenger chooses the terms and the guest confirms them before the countdown.
- Play for free or stake K4 XP. SQLite and MySQL store arena positions, preferences, statistics and match history.
- Create spawn pairs with `!dadmin` in an existing arena. Use `!dbot` to practise as the only human on the server.

This repository contains source code. For a live server use CounterStrikeSharp **1.0.381+**, [K4-System](https://github.com/karola3vax/K4-System) with its shared API and the Duels Panorama addon. The HUD runs independently of PMM. See [installation](INSTALL.md) and [changes](CHANGELOG.md).

### What changed in 0.1.1

Live knife challenges now use the round clock, with at least 30 seconds to fight after the countdown. On bomb maps CT wins on timeout. Both survivors get their gear back and take no damage until the round restarts. Parallel arena fights no longer cost a team its round point or payout. Thanks to **Star** for the performance improvements.

**Upgrading from 0.1.0 SQL?** Use `K4-System-Duels-0.1.1-update.zip`. Keep your configs, database, translations and Workshop addon. [Upgrade instructions](INSTALL.md#upgrade-from-010-sql) · [GitHub releases](https://github.com/RRimmer/K4-System-Duels/releases)

### Steam Workshop · MultiAddonManager

[The addon is already available on Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3823363089). Add this line to your MultiAddonManager configuration.

```cfg
mm_extra_addons "3823363089"
```

To build your own addon, copy `Content-addonmanager/panorama/` into your addon’s content folder, compile with Workshop Tools, publish and use its ID in MultiAddonManager.

### Build from source

Use the .NET 10 SDK. Run these commands from the repository root. Tests use temporary SQLite storage and inspect the editable Panorama files.

```sh
dotnet restore K4-System-Duels.sln
dotnet build K4-System-Duels.sln -c Release --no-restore
dotnet run --project tests -c Release --no-build
```

The default build uses the CounterStrikeSharp.API 1.0.380 NuGet reference for compilation. To compile against the installed server API instead, pass `-p:CssRoot="C:/path/to/addons/counterstrikesharp"` to `dotnet build` with restore enabled. The plugin requires API 381 at runtime. Use the original shared DLL from K4-System on the server.

For a full package on Windows, install CS2 Workshop Tools and run the following in PowerShell 7. Adjust the Steam path as needed. The scripts generate `Game-addonmanager/` and both ZIPs under `release/`.

```powershell
./compile-panorama.ps1 -Cs2Root 'C:/Program Files (x86)/Steam/steamapps/common/Counter-Strike Global Offensive'
./pack.ps1
```

## Русский

**K4-System-Duels 0.1.1** от **Rimmer** добавляет арены 1 на 1 в CS2. Погибшие игроки и наблюдатели вызывают соперника через `!d`. Последние два живых противника могут начать дуэль пятью ударами ножа по стене до установки бомбы.

- Игроки выбирают оружие, комплект, режим и ставку опыта K4. Вызов и условия можно подтвердить в меню или командой `!dy`, отказаться — через `!dn`.
- В истории доступны дата, участники, условия, длительность и результат каждого боя. Личные настройки, рейтинг и арены хранятся в SQLite или MySQL.
- Создатель отмечает точки на готовой карте через `!dadmin`. Если на сервере нет других людей, можно проверить арену с ботом через `!dbot`.

### Что изменилось в 0.1.1

После вызова ножом последние Т и КТ играют по часам раунда. После отсчёта у них будет минимум 30 секунд боя. На картах с закладкой бомбы при таймауте побеждают КТ. Оба выживших получают своё снаряжение и защиту от урона до следующего раунда. Исправили потерю командного очка и выплаты при параллельной дуэли на арене. Спасибо **Star** за оптимизацию.

**Обновляетесь с 0.1.0 SQL?** Возьмите `K4-System-Duels-0.1.1-update.zip`. Сохраните конфиги, базу, переводы и аддон из Мастерской. [Как обновиться](INSTALL.md#обновление-с-010-sql) · [Релизы на GitHub](https://github.com/RRimmer/K4-System-Duels/releases)

### Steam Workshop · MultiAddonManager

[Аддон уже загружен в Steam Workshop](https://steamcommunity.com/sharedfiles/filedetails/?id=3823363089). Добавьте строку в конфигурацию MultiAddonManager.

```cfg
mm_extra_addons "3823363089"
```

Если хотите свой аддон, скопируйте `Content-addonmanager/panorama/` в папку исходников аддона, соберите его в Workshop Tools, опубликуйте и укажите свой ID в MultiAddonManager.

### Сборка и доработка

Для сборки нужен .NET 10 SDK. Выполните команды из [Build from source](#build-from-source). По умолчанию проект компилируется с API 1.0.380 из NuGet. Для сборки со своей серверной библиотекой выполните `dotnet build -c Release -p:CssRoot="C:/путь/к/addons/counterstrikesharp"`. Для запуска нужны CounterStrikeSharp **1.0.381+**, K4-System с общим API и клиентский аддон Duels. PMM устанавливать не требуется.

Для тестов достаточно исходников Panorama. Для упаковки обеих частей запустите в Windows скрипты из примера выше с PowerShell 7 и CS2 Workshop Tools. Готовые архивы появятся в `release/`. [Инструкция по установке и настройке](INSTALL.md) · [История изменений](CHANGELOG.md).

| Files / Файлы | Purpose / Назначение |
| --- | --- |
| [Plugin.cs](src/Plugin.cs) · [Rules.cs](src/Rules.cs) | Invitations and fight stages / Приглашения и этапы дуэли |
| [Arena.cs](src/Arena.cs) · [Admin.cs](src/Admin.cs) | Combat and spawn editor / Бой и редактор точек |
| [RoundGuards.cs](src/RoundGuards.cs) · [RoundRestart.cs](src/RoundRestart.cs) | Team score and restart delay / Счёт команд и пауза перед рестартом |
| [Rewards.cs](src/Rewards.cs) · [History.cs](src/History.cs) · [Database.cs](src/Database.cs) | XP, history and SQL / Ставки, история и хранение данных |
| [Panorama.cs](src/Panorama.cs) · [Content-addonmanager](Content-addonmanager/panorama) | HUD events, XML, CSS and textures / События меню, разметка, стили и текстуры |
| [config](config.example.jsonc) · [storage](storage.example.jsonc) · [Lang](Lang) | Defaults and translations / Настройки и переводы |
| [K4-SharedApi](K4-SharedApi) · [tests](tests) | Shared interface and tests / Общий интерфейс и проверки |

**Credits** · [K4-System](https://github.com/karola3vax/K4-System) by karola3vax · [Shared API license](LICENSE-K4-SharedApi.md) · [Third-party notices](THIRD_PARTY_NOTICES.md)
