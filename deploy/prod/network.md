# Сеть и подключение сервера

[English](network.en.md) · **Русский**

Выберите [домен и Caddy](#домен-и-caddy) или [публичный IPv4 и Noise](#публичный-ipv4-и-noise).
В примерах сервер Rokat расположен на `192.168.1.48`. При пробросе портов сохраняйте их номера.

## Домен и Caddy

Направьте домен на публичный адрес Caddy. В качестве адреса медиа укажите вручную
публичный IPv4, на который поступает UDP. В обычном Compose это `Rokat__MediaIp`.
Если IP изменится, обновите значение и повторно примените конфигурацию.

| Внешние порты | Куда пробросить |
| --- | --- |
| TCP 80 и 443 | Caddy для перенаправления HTTP, проверки домена и HTTPS |
| UDP 7882 | Rokat, SFU |
| UDP 3478 | Rokat, STUN и TURN |
| UDP 30000–30049 | Rokat, ретрансляция TURN |

Caddy управляет [сертификатом HTTPS](https://caddyserver.com/docs/automatic-https)
и передаёт запросы на внутренний HTTP-порт 5080. Обычный [reverse_proxy](https://caddyserver.com/docs/caddyfile/directives/reverse_proxy)
поддерживает HTTP/1.1 Upgrade и WebSocket. Входящие вебхуки работают через HTTPS.

### Caddy на отдельном хосте

В примере Caddy работает на `192.168.1.152`. Добавьте в Caddyfile свой домен и адрес Rokat.

```caddy
chat.example.com {
    reverse_proxy 192.168.1.48:5080
}
```

Разрешите доступ к TCP 5080 только с `192.168.1.152`. Укажите этот IP как доверенный прокси.
В [обычном Compose](README.md#домен-и-caddy) выберите `"192.168.1.48:5080:8080/tcp"`.

### Caddy на Docker-хосте

Если Caddy запущен прямо на хосте, оставьте `"127.0.0.1:5080:8080/tcp"`
и укажите в Caddyfile `reverse_proxy 127.0.0.1:5080`. В `Rokat__TrustedProxyIp`
нужен адрес, с которого контейнер получает запросы Caddy. Обычно это шлюз сети Docker.
Для проекта `rokat` с одним файлом Compose узнайте адрес шлюза в каталоге установки.

```sh
docker compose create rokat-server
docker network inspect rokat_default --format '{{(index .IPAM.Config 0).Gateway}}'
```

## Публичный IPv4 и Noise

Подставьте публичный IPv4 в `http://PUBLIC_IPV4:5080`. Клиент устанавливает
защищённое соединение Noise напрямую. Медиа использует тот же IPv4.
В [обычном Compose](README.md#публичный-ipv4-и-noise) выберите `"5080:8080/tcp"`.

| Внешние порты | Куда пробросить |
| --- | --- |
| TCP 5080 | Rokat, подключение клиента |
| UDP 7882 | Rokat, SFU |
| UDP 3478 | Rokat, STUN и TURN |
| UDP 30000–30049 | Rokat, ретрансляция TURN |

## Внутренняя сеть

Оставьте API SFU (5091), проверку состояния (8081) и MariaDB (3306) внутри сети.
Встроенный TURN связывается с SFU локально. Клиентам в домашней сети
нужен доступ к публичным адресам сервера и TURN.

## Увеличенные UDP-буферы

Для Docker Engine с правами root без `userns-remap` используйте файл Compose
и образ SFU одного выпуска. Если в логах SFU есть предупреждение `check net.core.rmem_max`,
раскомментируйте обе строки в разделе `rokat-sfu` и выполните `docker compose up -d --wait`.

```yaml
    user: "0:0"
    cap_add: [NET_ADMIN]
```

SFU запустится от root внутри контейнера и сможет управлять общей сетью сервера и SFU.
Он запросит по 2 МиБ для медиа и слушателя TURN и по 1 МиБ для каждого реле TURN.
Лимит хоста сохранится. При отказе ядра SFU продолжит работу с доступным буфером.
Перезапуск SFU прервёт активные звонки.

## TURN поверх TLS

Для дополнительного TCP-подключения к TURN пробросьте TCP 5349 на узел TURN.
Имя должно вести на этот узел и совпадать с сертификатом.

### Один файл Compose и дополнение TURN

Сохраните [compose.turn-tls.yaml](compose.turn-tls.yaml) рядом с `compose.yaml`.
Для Noise или отдельного узла Caddy укажите `ROKAT_TURN_TLS_HOST` в дополнении.
Положите `cert.pem` и `key.pem` в каталог `turn-tls`, дайте UID 1654 право чтения и запустите проект.

```bash
docker compose -f compose.yaml -f compose.turn-tls.yaml up -d --wait
```

### Установка из архива

При [настройке из архива](bundle.md#настройка) укажите домен TURN через `--turn-host`.
Перед запуском задайте `ROKAT_TURN_TLS_PORT=5349` в `/srv/rokat/config/.env`.
Положите `cert.pem` и `key.pem` в `/srv/rokat/config/turn-tls` и дайте UID 1654 право чтения.
