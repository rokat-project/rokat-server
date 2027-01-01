# Docker Compose из архива выпуска

[English](bundle.en.md) · **Русский** · [Установка из одного файла](README.md)

Архив содержит файлы Compose и скрипты установки, резервного копирования и обновления.
Нужны Linux x64, Docker Engine, Docker Compose 2.24+, Python 3, OpenSSL и `flock`.

## Подготовка

Скачайте `Rokat-server-*-linux-x64-compose.tar.gz` из [GitHub Releases](https://github.com/rokat-project/rokat-server/releases/latest)
в пустой каталог. Распакуйте комплект и запустите `load-images.sh`. Скрипт проверит
файлы и скачает из GHCR образы сервера и SFU для выбранного выпуска.

```bash
sudo install -d -o root -g root -m 755 /srv/rokat/releases
sudo tar --no-same-owner -xzf Rokat-server-*-linux-x64-compose.tar.gz -C /srv/rokat/releases
cd /srv/rokat/releases/Rokat-server-*-linux-x64-compose
sudo bash prod/load-images.sh
```

## Настройка

Выберите один способ подключения и выполните соответствующую команду `init.sh`.
По умолчанию используется SQLite. Для MariaDB добавьте к команде `--database-provider mariadb`.
Скрипт создаст пароли и выберет нужный файл Compose.

### Домен и Caddy

Укажите свой домен и публичный IPv4 для UDP вместо `PUBLIC_IPV4`.
В примере Caddy работает на `192.168.1.152`, Docker — на `192.168.1.48`.

```bash
sudo bash prod/init.sh --config-dir /srv/rokat/config \
  --public-url https://chat.example.com --node-ip PUBLIC_IPV4 \
  --trusted-proxy 192.168.1.152 --http-bind-ip 192.168.1.48
```

[Настройте Caddy и проброс портов](network.md#домен-и-caddy).
Если Caddy работает на самом Docker-хосте, опустите `--http-bind-ip` и укажите
в `--trusted-proxy` IP, с которого контейнер получает запросы прокси.

[Перейти к запуску](#первый-вход)

### Публичный IPv4 и Noise

Подставьте публичный IPv4 сервера и [пробросьте порты](network.md#публичный-ipv4-и-noise).

```bash
sudo bash prod/init.sh --config-dir /srv/rokat/config \
  --public-url http://PUBLIC_IPV4:5080
```

## Первый вход

```bash
sudo bash prod/operations.sh --config-dir /srv/rokat/config up
sudo bash prod/operations.sh --config-dir /srv/rokat/config show-setup-password
```

Добавьте адрес из `--public-url` в клиенте Rokat и введите стартовый пароль.
Первый профиль станет владельцем сервера. После настройки сервер отправит на rokat.net
одно обезличенное событие установки. Публикацию в каталоге можно включить отдельно в Rokat Network.

## Подключение действующего проекта SQLite

Если сервер уже работает из одного файла Compose, распакуйте комплект с теми же
образами и выполните в каталоге выпуска следующие команды.

```bash
sudo bash prod/load-images.sh
sudo bash prod/init.sh --config-dir /srv/rokat/config --from-compose
sudo bash prod/operations.sh --config-dir /srv/rokat/config status
```

Если имя проекта отличается от `rokat`, добавьте `--project-name NAME` к `init.sh`.
Для обслуживания используйте созданный каталог конфигурации. Храните резервную копию
базы вместе с файлами сервера, конфигурацией и секретами.

[Обновление и восстановление](updates.md)
