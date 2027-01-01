# ![Rokat Server](.github/readme/cover.svg)

<p align="center">
  <strong>Бесплатный сервер Rokat для вашего сообщества</strong><br>
  Размещайте на своём оборудовании или VPS. Управляйте сервером прямо из клиента Rokat.
</p>

<p align="center"><a href="README.md">🇬🇧 English</a> · <strong>🇷🇺 Русский</strong></p>

<p align="center">
  <a href="#установка"><img src=".github/readme/showcase/install.ru.svg" alt="Установить сервер" height="34"></a>&nbsp;
  <a href="https://app.lava.top/xralex?tabId=donate"><img src=".github/readme/support.ru.svg" alt="Поддержать Rokat" height="34"></a>
  <br><sub><a href="https://github.com/rokat-project/rokat-server/releases/latest"><b>Скачать</b></a> · <a href="https://github.com/rokat-project/rokat-server/releases">Выпуски</a> · <a href="#если-вы-нашли-ошибку">Сообщить об ошибке</a></sub>
  <br><sub>Rokat живёт только благодаря вашим пожертвованиям. Спасибо!</sub>
</p>

## Возможности

- **Каналы** Текстовые чаты, форумы, постоянные и временные голосовые комнаты
- **Голос и трансляции** SFU для передачи голоса, видео и демонстрации экрана без перекодирования. STUN и TURN для прямых и ретранслируемых соединений
- **Доступ** Роли, индивидуальные права для каналов, пароль сервера и ссылки-приглашения
- **Модерация** Блокировки, фильтры спама, запрещённых слов и массовых упоминаний, журналы событий
- **Хранение данных** SQLite или MariaDB, квоты на общие файлы, ограничения на загрузку и сроки хранения сообщений
- **Интеграции** [Боты](https://github.com/rokat-project/rokat-contracts/blob/master/schemas/bot/bots.yaml) и вебхуки с отдельными разрешениями
- **Независимость** Каждый сервер работает отдельно от других. Публикация в каталоге Rokat Network по желанию владельца

<table>
  <tr>
    <td width="50%" align="center"><a href=".github/readme/showcase/roles.png"><img src=".github/readme/showcase/roles.png" alt="Настройка прав роли на сервере" width="100%"></a><br><b>Роли и права доступа</b></td>
    <td width="50%" align="center"><a href=".github/readme/showcase/invites.png"><img src=".github/readme/showcase/invites.png" alt="Настройка приглашений и подключений к серверу" width="100%"></a><br><b>Приглашения</b></td>
  </tr>
  <tr>
    <td align="center"><a href=".github/readme/showcase/retention.png"><img src=".github/readme/showcase/retention.png" alt="Настройка сроков хранения данных на сервере" width="100%"></a><br><b>Хранение данных</b></td>
    <td align="center"><a href=".github/readme/showcase/bots.png"><img src=".github/readme/showcase/bots.png" alt="Настройка разрешений бота" width="100%"></a><br><b>Интеграции</b></td>
  </tr>
</table>

## Установка

Выберите одно руководство. В каждом описано, как запустить сервер и SFU и получить стартовый пароль.

| Способ | Когда выбрать |
| --- | --- |
| [Docker Compose из одного файла](deploy/prod/README.md) | Для запуска через `docker compose up -d`. Выберите файл для SQLite или MariaDB. |
| [Docker Compose из архива выпуска](deploy/prod/bundle.md) | Для установки конкретной версии со скриптами резервного копирования и обновления. |
| [Proxmox LXC](deploy/proxmox/README.md) | Для установки в контейнер Debian 13 на Proxmox VE. |

Для Docker нужны Linux x64, Docker Engine и Compose 2.24+.

### Сеть

- [Домен и Caddy](deploy/prod/network.md#домен-и-caddy) — укажите домен, публичный IPv4 для медиа и IP прокси. Caddy обслуживает HTTPS и входящие вебхуки.
- [Публичный IPv4 и Noise](deploy/prod/network.md#публичный-ipv4-и-noise) — укажите IP в адресе сервера. Клиент подключается напрямую.

В обоих случаях боты используют основной адрес сервера, а голос и видео идут по UDP прямо на сервер.

### Первый вход

Добавьте сервер в [клиенте Rokat](https://github.com/rokat-project/rokat-client/blob/master/README.ru.md)
и введите стартовый пароль. Ваш профиль станет владельцем сервера.
Задайте название, настройте доступ и отправьте участникам приглашение из настроек сервера.

## Данные и обслуживание

История каналов и общие файлы хранятся на вашем сервере. История личных сообщений остаётся на устройствах участников; сервер временно хранит зашифрованные сообщения до подтверждения доставки или до семи суток

Обновление запускает владелец сервера.

[Резервное копирование, обновление и восстановление](deploy/prod/updates.md)

## Если вы нашли ошибку

Проверьте [GitHub Issues](https://github.com/rokat-project/rokat-server/issues). Дополните существующий отчёт или [создайте новую задачу](https://github.com/rokat-project/rokat-server/issues/new)

<details>
<summary>Что указать в отчёте об ошибке</summary>

1. Краткое описание проблемы
2. Версии сервера и клиента, ОС, способ установки и тип базы данных
3. Шаги воспроизведения, частота возникновения
4. Ожидаемый и фактический результат, точный текст ошибки
5. Относящиеся к проблеме журналы сервера или SFU

</details>

## Благодарности

Спасибо всем, кто создаёт и поддерживает библиотеки с открытым исходным кодом, на которых построен Rokat!

<details>
<summary><strong>Библиотеки сервера</strong></summary>

<p align="center">
  <img src=".github/readme/open-source.svg" width="100%" alt="Rokat ♥ Open Source">
</p>

<table>
  <tr><th colspan="2">Соединения и хранение данных</th></tr>
  <tr>
    <td width="480" align="center"><a href="https://github.com/dotnet/aspnetcore"><img src="https://raw.githubusercontent.com/dotnet/brand/HEAD/logo/dotnet-logo.png" alt="" height="40"><br><strong>ASP.NET Core</strong></a><br><sub>HTTP API и SignalR</sub></td>
    <td width="480" align="center"><a href="https://www.nuget.org/packages/System.IdentityModel.Tokens.Jwt"><strong>IdentityModel (JWT)</strong></a><br><sub>Токены доступа</sub></td>
  </tr>
  <tr>
    <td width="480" align="center"><a href="https://www.nuget.org/packages/Microsoft.EntityFrameworkCore.Sqlite"><img src="https://raw.githubusercontent.com/dotnet/efcore/HEAD/logo/ef-logo.png" alt="" height="40"><br><strong>EF Core SQLite</strong></a><br><sub>Хранение данных в SQLite</sub></td>
    <td width="480" align="center"><a href="https://github.com/microting/Pomelo.EntityFrameworkCore.MySql"><img src="https://raw.githubusercontent.com/microting/Pomelo.EntityFrameworkCore.MySql/HEAD/icon.png" alt="" height="40"><br><strong>Microting EF Core MySQL</strong></a><br><sub>Поддержка MariaDB</sub></td>
  </tr>
  <tr>
    <td colspan="2" width="960" align="center"><a href="https://github.com/pion"><img src="https://github.com/pion.png?size=64" alt="" height="40"><br><strong>Pion (WebRTC, TURN)</strong></a><br><sub>Передача голоса и видео</sub></td>
  </tr>
  <tr><th colspan="2">Сообщения и файлы</th></tr>
  <tr>
    <td width="480" align="center"><a href="https://github.com/xoofx/markdig"><img src="https://raw.githubusercontent.com/xoofx/markdig/HEAD/img/markdig.png" alt="" height="40"><br><strong>Markdig</strong></a><br><sub>Разбор Markdown</sub></td>
    <td width="480" align="center"><a href="https://github.com/AngleSharp/AngleSharp"><img src="https://raw.githubusercontent.com/AngleSharp/AngleSharp/HEAD/logo.png" alt="" height="40"><br><strong>AngleSharp</strong></a><br><sub>Предпросмотр ссылок</sub></td>
  </tr>
  <tr>
    <td width="480" align="center"><a href="https://github.com/tusdotnet/tusdotnet"><img src="https://raw.githubusercontent.com/tusdotnet/tusdotnet/HEAD/icon.png" alt="" height="40"><br><strong>tusdotnet</strong></a><br><sub>Загрузка файлов с докачкой</sub></td>
    <td width="480" align="center"><a href="https://github.com/adamhathcock/sharpcompress"><strong>SharpCompress</strong></a><br><sub>Чтение архивов</sub></td>
  </tr>
  <tr>
    <td width="480" align="center"><a href="https://github.com/dotnet/SkiaSharp"><img src="https://raw.githubusercontent.com/dotnet/SkiaSharp/HEAD/images/nuget.png" alt="" height="40"><br><strong>SkiaSharp</strong></a><br><sub>Аватары и баннеры</sub></td>
    <td width="480" align="center"><a href="https://ffmpeg.org/"><img src="https://github.com/FFmpeg.png?size=64" alt="" height="40"><br><strong>FFmpeg</strong></a><br><sub>Миниатюры и анимации</sub></td>
  </tr>
  <tr><th colspan="2">Надёжность и диагностика</th></tr>
  <tr>
    <td width="480" align="center"><a href="https://github.com/App-vNext/Polly"><img src="https://raw.githubusercontent.com/App-vNext/Polly/HEAD/Polly-Logo.png" alt="" height="40"><br><strong>Polly</strong></a><br><sub>Повторные запросы и тайм-ауты</sub></td>
    <td width="480" align="center"><a href="https://serilog.net/"><img src="https://raw.githubusercontent.com/serilog/serilog/HEAD/assets/icon.png" alt="" height="40"><br><strong>Serilog</strong></a><br><sub>Журналы сервера</sub></td>
  </tr>
</table>

<p align="center"><sub><a href="THIRD-PARTY-NOTICES.txt">Лицензии и уведомления сторонних проектов</a></sub></p>

</details>

---

<p align="center">
  <a href="https://github.com/rokat-project/rokat-client/blob/master/README.ru.md"><img src=".github/readme/showcase/client.ru.svg" alt="Клиент Rokat" height="34"></a>
  <a href="https://rokat.net/wiki.html?lang=ru"><img src=".github/readme/showcase/wiki.ru.svg" alt="Документация" height="34"></a>
  <a href="https://rokat.net/?lang=ru"><img src=".github/readme/showcase/site.ru.svg" alt="Rokat.net" height="34"></a>
</p>
<p align="center"><a href="LICENSE">Лицензия Rokat</a>
</p>
