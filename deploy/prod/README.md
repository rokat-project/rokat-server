# Rokat из одного файла Docker Compose

[English](README.en.md) · **Русский** · [Установка из архива со скриптами](bundle.md) · [Proxmox LXC](../proxmox/README.md)

Нужны Linux x64, Docker Engine и Docker Compose 2.24+. Выберите одну базу и один способ подключения.

## Быстрый запуск

### SQLite

Сохраните [compose.yaml](compose.yaml) в пустой каталог. SQLite встроена в сервер.
Переходите к [Caddy](#домен-и-caddy) или [Noise](#публичный-ipv4-и-noise).

### MariaDB

Сохраните [compose.mariadb.yaml](compose.mariadb.yaml) в пустой каталог **под именем `compose.yaml`**.
MariaDB запустится в отдельном контейнере. В каталоге установки один раз создайте пароли от root.

```bash
(
  set -e
  umask 077
  mkdir -m 700 secrets
  openssl rand -hex 36 > secrets/mariadb-root-password
  openssl rand -hex 36 > secrets/mariadb-password
  chown 1654:1654 secrets/mariadb-password
)
```

## Домен и Caddy

В примере Caddy работает на `192.168.1.152`, а Docker с Rokat — на `192.168.1.48`.
В `rokat-server.environment` укажите свой домен, публичный IPv4 для UDP вместо
`PUBLIC_IPV4` и локальный IP Caddy.

```yaml
Rokat__PublicServerUrl: https://chat.example.com
Rokat__MediaIp: PUBLIC_IPV4
Rokat__TrustedProxyIp: 192.168.1.152
```

В `ports` замените строку TCP на `"192.168.1.48:5080:8080/tcp"`.
Разрешите доступ к TCP 5080 только с Caddy. Добавьте в Caddyfile свой домен и адрес Docker-хоста.

```caddy
chat.example.com {
    reverse_proxy 192.168.1.48:5080
}
```

- Пробросьте TCP 80 и 443 на Caddy.
- Пробросьте UDP 7882, 3478 и 30000–30049 на Docker-хост.

Если Caddy работает [на самом Docker-хосте](network.md#caddy-на-docker-хосте), оставьте привязку к `127.0.0.1` и проверьте IP прокси.

[Запустить сервер и получить пароль](#первый-вход)

## Публичный IPv4 и Noise

В `rokat-server.environment` замените три строки Caddy одной строкой со своим публичным IPv4.
Сервер использует этот же IP для медиа.

```yaml
Rokat__PublicServerUrl: http://PUBLIC_IPV4:5080
```

В `ports` замените строку TCP на `"5080:8080/tcp"`.
Пробросьте TCP 5080 и UDP 7882, 3478 и 30000–30049 на Docker-хост.

## Первый вход

Запустите сервер и получите стартовый пароль в каталоге с `compose.yaml`.

```bash
docker compose up -d --wait
docker compose exec -T --user 1654:1654 rokat-server cat /data/secrets/setup-password
```

Добавьте в клиенте Rokat адрес из `Rokat__PublicServerUrl` и введите стартовый пароль.
Первый профиль станет владельцем сервера.

После настройки сервер отправит на rokat.net одно обезличенное событие установки.
Публикацию в каталоге можно включить отдельно в Rokat Network.

[Сеть, NAT и TURN](network.md) · [Обновление и восстановление](updates.md)
