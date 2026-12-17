"""Сервер AdminEye.

Делает две вещи одновременно:
  1. порт 9000 - принимает агентов (TCP, JSON-строки): метрики и канал экрана;
  2. порт 8000 - отдаёт веб-страницу (с входом по паролю) и данные для неё.

Запуск:  python server/server.py
Страница: http://localhost:8000  (с другого устройства: http://<IP сервера>:8000)

Настройки через переменные окружения:
  NODEWATCH_USER      логин для сайта      (по умолчанию admin)
  NODEWATCH_PASSWORD  пароль для сайта     (по умолчанию admin)
  NODEWATCH_TOKEN     токен для агентов    (по умолчанию change-me)
"""
import asyncio
import base64
import hmac
import json
import logging
import math
import os
import secrets
import socket
import time
from urllib.parse import parse_qs, urlparse

HOST = "0.0.0.0"      # слушаем на всех сетевых интерфейсах
AGENT_PORT = 9000     # сюда подключаются агенты
WEB_PORT = 8000       # сюда заходит браузер
TIMEOUT = 15          # тишина до первого ответа агента (потом считаем от интервала)
MAX_FRAME = 5_000_000  # максимальный размер одного кадра экрана, байт
# клавиши, которые можно передавать по имени (остальное - один символ)
NAMED_KEYS = {"Enter", "Backspace", "Tab", "Escape", "Delete", "Insert", "Home", "End",
              "PageUp", "PageDown", "ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight"}
NAMED_KEYS |= {f"F{i}" for i in range(1, 13)}
BASE_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))

ADMIN_USER = os.environ.get("NODEWATCH_USER", "admin")
ADMIN_PASSWORD = os.environ.get("NODEWATCH_PASSWORD", "admin")
AGENT_TOKEN = os.environ.get("NODEWATCH_TOKEN", "change-me")
SESSION_TTL = 3600    # сессия живёт 1 час

nodes = {}      # имя узла -> его данные (cpu, ram, interval, online ...)
events = []     # последние события для журнала на странице
sessions = {}   # токен сессии -> время окончания
screens = {}    # имя узла -> канал экрана {writer, frame, seq, viewers}

logging.basicConfig(level=logging.INFO, format="%(asctime)s %(levelname)s %(message)s")
logger = logging.getLogger("nodewatch.server")
EXTRA_METRICS = ("disk", "net_up", "net_down", "uptime", "gpu", "gpu_mem")


def metric_value(value, percentage=False):
    """Не допускаем некорректные числа в карточки и историю."""
    if isinstance(value, bool) or not isinstance(value, (int, float)):
        return None
    if not math.isfinite(value) or value < 0 or (percentage and value > 100):
        return None
    return value


def is_online(node):
    return bool(node.get("online") and
                time.time() - node["last_seen"] < node.get("timeout", TIMEOUT))


def control_online(node):
    return bool(node.get("paused") and node.get("connected") and
                time.time() - node.get("control_seen", 0) < node.get("timeout", TIMEOUT))


def log_event(text):
    line = f"{time.strftime('%H:%M:%S')}  {text}"
    logger.info(text)
    events.append(line)
    del events[:-50]  # храним только последние 50


def same(a, b):
    """Сравнение строк без утечки по времени."""
    return hmac.compare_digest(str(a).encode(), str(b).encode())


def valid_url(value):
    if not isinstance(value, str) or len(value) > 2048 or any(c.isspace() for c in value):
        return False
    parsed = urlparse(value)
    return parsed.scheme in ("http", "https") and bool(parsed.hostname) and not parsed.username


def presentation_command(data):
    """Принимаем только веб-ссылки и растровые фотографии, без команд ОС."""
    if not isinstance(data, dict):
        raise ValueError("bad command")
    if data.get("type") == "url" and valid_url(data.get("url")):
        return {"type": "url", "url": data["url"]}
    if data.get("type") == "photo":
        raw = base64.b64decode(data.get("image", ""), validate=True)
        if 0 < len(raw) <= 2_000_000 and (raw.startswith(b"\xff\xd8\xff") or raw.startswith(b"\x89PNG\r\n\x1a\n")):
            return {"type": "photo", "image": data["image"]}
    raise ValueError("bad command")


# ---------------------------------------------------------------- агенты (TCP)
def send_cmd(ch, msg):
    """Отправить команду агенту по каналу экрана."""
    try:
        ch["writer"].write((json.dumps(msg) + "\n").encode())
    except (ConnectionError, RuntimeError):
        pass


async def handle_screen(reader, writer, name, addr):
    """Канал экрана: агент шлёт кадры (JPEG), сервер шлёт команды (мышь)."""
    old = screens.get(name)
    if old and not old["writer"].is_closing():
        # Не вытесняем живой канал вторым агентом с тем же именем.
        writer.close()
        return
    ch = {"writer": writer, "frame": None, "seq": 0, "viewers": 0}
    screens[name] = ch
    log_event(f"[screen] {name}: канал экрана подключён ({addr[0]})")
    try:
        while True:
            # агент шлёт ping раз в 10 с, даже когда экран не смотрят
            header = await asyncio.wait_for(reader.readline(), timeout=30)
            if not header:
                break
            msg = json.loads(header.decode())
            if msg.get("type") == "frame":
                size = int(msg["size"])
                if not 0 < size <= MAX_FRAME:
                    break
                ch["frame"] = await asyncio.wait_for(reader.readexactly(size), 10)
                ch["seq"] += 1
    except (asyncio.TimeoutError, asyncio.IncompleteReadError, ConnectionError,
            ValueError, KeyError):
        pass
    finally:
        if screens.get(name) is ch:
            del screens[name]
            log_event(f"[screen] {name}: канал экрана закрыт")
        writer.close()


async def handle_agent(reader, writer):
    addr = writer.get_extra_info("peername")
    name = None
    timeout = TIMEOUT
    try:
        while True:
            # ждём строку от агента; тишина дольше timeout = узел пропал
            line = await asyncio.wait_for(reader.readline(), timeout=timeout)
            if not line:  # пустая строка = агент закрыл соединение
                break
            data = json.loads(line.decode())

            if not same(data.get("token", ""), AGENT_TOKEN):
                log_event(f"[!] {addr[0]}: неверный токен агента, отклонён")
                break

            if data.get("type") == "screen":   # это канал экрана, не метрики
                await handle_screen(reader, writer, str(data["name"]), addr)
                return

            name = data["name"]
            if not isinstance(name, str) or not name:
                raise ValueError("неверное имя узла")
            existing = nodes.get(name, {})
            if (is_online(existing) or control_online(existing)) and existing.get("conn") != id(writer):
                writer.close()
                return
            if data.get("type") == "control":
                if data.get("paused") is not True or data.get("remote_pause") is not True:
                    raise ValueError("неверное сообщение фоновой связи")
                node = nodes.setdefault(name, {"interval": 5, "cpu": None, "ram": None, "last_seen": 0})
                if not node.get("paused"):
                    log_event(f"[pause] {name}: мониторинг остановлен, фоновая связь активна")
                    ch = screens.get(name)
                    if ch:
                        send_cmd(ch, {"cmd": "stop"})
                        ch["frame"] = None
                node.update(paused=True, online=False, connected=True, control_seen=time.time(),
                            conn=id(writer), ip=addr[0], remote_pause=True, timeout=8)
                reply = {"type": "ack", "interval": node["interval"]}
                command = node.get("command")
                if command == "pause_agent":
                    node.pop("command")  # агент подтвердил паузу
                elif command == "resume_agent":
                    reply["command"] = command  # повторяем до получения метрик
                writer.write((json.dumps(reply) + "\n").encode())
                await writer.drain()
                timeout = 8
                continue
            cpu = metric_value(data["cpu"], True)
            ram = metric_value(data["ram"], True)
            if cpu is None or ram is None:
                raise ValueError("неверные CPU/RAM")
            node = nodes.setdefault(name, {"interval": 5})
            remote_pause = data.get("remote_pause") is True
            command = node.get("command")
            if command == "resume_agent":
                node.pop("command")  # агент снова прислал метрики
                log_event(f"[cmd] {name}: мониторинг возобновлён")
            elif command == "pause_agent" and not remote_pause:
                node.pop("command")
            reply = {"type": "ack", "interval": node["interval"]}
            if command == "pause_agent" and remote_pause:
                reply["command"] = command  # повторяем до сообщения фоновой связи
            elapsed = time.time() - node.get("last_seen", 0)
            if elapsed < node["interval"] and not node.get("paused"):
                # Старый агент или переподключение не ускоряют обновление метрик.
                writer.write((json.dumps(reply) + "\n").encode())
                await writer.drain()
                timeout = node["interval"] * 2 + 5
                node["timeout"] = timeout
                continue
            if not node.get("online"):
                log_event(f"[+] {name} подключился ({addr[0]})")
            node.update(
                cpu=cpu, ram=ram, ip=addr[0],
                last_seen=time.time(), online=True, conn=id(writer),
                paused=False, connected=True, control_seen=time.time(),
            )
            node["presentation"] = data.get("presentation") is True
            node["remote_stop"] = data.get("remote_stop") is True
            node["remote_pause"] = remote_pause
            for key in EXTRA_METRICS:
                value = metric_value(data.get(key), key in ("disk", "gpu", "gpu_mem"))
                if value is None:
                    node.pop(key, None)
                else:
                    node[key] = value
            now = time.time()
            disk_name = data.get("disk_name")
            if "disk" in node and isinstance(disk_name, str) and len(disk_name) <= 100:
                node["disk_name"] = disk_name
            else:
                node.pop("disk_name", None)
            history = node.setdefault("history", [])
            history.append({"time": now, "cpu": cpu, "ram": ram})
            history[:] = [p for p in history if now - p["time"] <= 600][-600:]
            alerts = node.setdefault("high_usage_since", {})
            for key in ("cpu", "ram", "gpu"):
                if node.get(key, 0) > 90 and now - alerts.get(key, 0) >= 60:
                    log_event(f"[!] {name}: {key.upper()} {node[key]:.0f}%")
                    alerts[key] = now

            # ответ в обратную сторону: интервал и (если есть) команда
            queue = node.setdefault("presentations", [])
            if queue and node["presentation"] and node.get("command") not in ("pause_agent", "stop_agent"):
                reply["presentation"] = queue.pop(0)
            command = node.get("command")
            if command and command != "pause_agent":
                reply["command"] = command
                node.pop("command")
                log_event(f"[cmd] {name}: отправлена команда {command}")
            writer.write((json.dumps(reply) + "\n").encode())
            await writer.drain()

            # агент теперь спит reply["interval"] секунд - ждём его с запасом
            timeout = reply["interval"] * 2 + 5
            node["timeout"] = timeout
    except asyncio.TimeoutError:
        log_event(f"[!] {name or addr} не отвечает (таймаут)")
    except (ConnectionError, ValueError, KeyError, TypeError) as e:
        log_event(f"[!] Ошибка с {name or addr}: {e!r}")
    finally:
        # помечаем offline, только если это ещё текущее соединение узла
        if name and nodes.get(name, {}).get("conn") == id(writer):
            nodes[name]["online"] = False
            nodes[name]["connected"] = False
            log_event(f"[-] {name} отключился")
        writer.close()


# ------------------------------------------------------------- браузер (HTTP)
def respond(writer, status, content_type, body, extra=""):
    head = (
        f"HTTP/1.1 {status}\r\n"
        f"Content-Type: {content_type}\r\n"
        f"Content-Length: {len(body)}\r\n"
        f"{extra}"
        "Cache-Control: no-store\r\n"
        "Connection: close\r\n\r\n"
    )
    writer.write(head.encode() + body)


async def read_request(reader):
    """Возвращает (строка запроса, заголовки, тело)."""
    request_line = (await asyncio.wait_for(reader.readline(), 5)).decode()
    headers = {}
    while True:
        h = await asyncio.wait_for(reader.readline(), 5)
        if h in (b"\r\n", b"\n", b""):
            break
        key, _, value = h.decode().partition(":")
        headers[key.strip().lower()] = value.strip()
    length = int(headers.get("content-length") or 0)
    body = b""
    if length < 0 or length > 2_800_000:
        raise ValueError("request too large")
    if length:
        body = await asyncio.wait_for(reader.readexactly(length), 20)
    return request_line, headers, body


def current_session(headers):
    """Токен сессии из cookie, если он ещё действителен."""
    for part in headers.get("cookie", "").split(";"):
        key, _, value = part.strip().partition("=")
        if key == "session" and sessions.get(value, 0) > time.time():
            return value
    return None


def nodes_snapshot():
    """Данные для страницы: список узлов и журнал событий."""
    now = time.time()
    result = []
    for name, n in nodes.items():
        online = is_online(n)
        result.append({
            "name": name, "ip": n.get("ip", ""), "online": online,
            "cpu": n["cpu"], "ram": n["ram"], "interval": n["interval"],
            "ago": round(now - n["last_seen"]) if n["last_seen"] else None,
            "received_at": n["last_seen"],
            "screen": name in screens,   # есть ли канал экрана
            "presentation": n.get("presentation", False),
            "remote_stop": n.get("remote_stop", False),
            "remote_pause": n.get("remote_pause", False),
            "paused": n.get("paused", False),
            "control_online": control_online(n),
            "pending_command": n.get("command"),
            "history": [p for p in n.get("history", []) if now - p["time"] <= 600],
            **{key: n[key] for key in EXTRA_METRICS if key in n},
            **({"disk_name": n["disk_name"]} if "disk_name" in n else {}),
        })
    return {"nodes": result, "events": events[-15:][::-1]}


async def stream_screen(reader, writer, name, ch, viewer_ip):
    """MJPEG-поток: браузер показывает его обычным <img>."""
    head = ("HTTP/1.1 200 OK\r\n"
            "Content-Type: multipart/x-mixed-replace; boundary=frame\r\n"
            "Cache-Control: no-cache\r\n"
            "Connection: close\r\n\r\n")
    writer.write(head.encode())
    ch["viewers"] += 1
    if ch["viewers"] == 1:
        send_cmd(ch, {"cmd": "start"})   # агент начинает слать кадры
    log_event(f"[screen] {name}: просмотр начат ({viewer_ip})")
    last = -1
    try:
        while screens.get(name) is ch and is_online(nodes.get(name, {})):
            if reader.at_eof() or writer.transport.is_closing():
                break  # браузер закрыл страницу
            if ch["frame"] and ch["seq"] != last:
                last = ch["seq"]
                frame = ch["frame"]
                part = (b"--frame\r\nContent-Type: image/jpeg\r\n"
                        b"Content-Length: " + str(len(frame)).encode() + b"\r\n\r\n"
                        + frame + b"\r\n")
                writer.write(part)
                await writer.drain()
            else:
                await asyncio.sleep(0.01)
    finally:
        ch["viewers"] -= 1
        if ch["viewers"] <= 0:
            send_cmd(ch, {"cmd": "stop"})   # некому смотреть - агент замолкает
        log_event(f"[screen] {name}: просмотр закончен ({viewer_ip})")


async def handle_http(reader, writer):
    try:
        request_line, headers, body = await read_request(reader)
        parts = request_line.split()
        if len(parts) < 2:
            return
        method, url = parts[0], urlparse(parts[1])
        query = parse_qs(url.query)
        peer = writer.get_extra_info("peername")[0]

        # --- публичные маршруты: страница, значок и вход
        if url.path == "/":
            with open(os.path.join(BASE_DIR, "web", "index.html"), "rb") as f:
                respond(writer, "200 OK", "text/html; charset=utf-8", f.read())

        elif url.path == "/admineye.ico" and method == "GET":
            with open(os.path.join(BASE_DIR, "CSharp-Agent", "AdminEye.ico"), "rb") as f:
                respond(writer, "200 OK", "image/x-icon", f.read())

        elif url.path == "/api/login" and method == "POST":
            try:
                creds = json.loads(body.decode())
            except ValueError:
                creds = {}
            ok_user = same(creds.get("user", ""), ADMIN_USER)
            ok_pass = same(creds.get("password", ""), ADMIN_PASSWORD)
            if ok_user and ok_pass:
                token = secrets.token_urlsafe(32)
                sessions[token] = time.time() + SESSION_TTL
                log_event(f"[auth] вход выполнен ({peer})")
                cookie = (f"Set-Cookie: session={token}; HttpOnly; "
                          f"SameSite=Strict; Path=/; Max-Age={SESSION_TTL}\r\n")
                respond(writer, "200 OK", "text/plain", b"ok", cookie)
            else:
                await asyncio.sleep(1)  # замедляем подбор пароля
                log_event(f"[auth] неудачный вход ({peer})")
                respond(writer, "401 Unauthorized", "text/plain", b"bad login")

        # --- всё остальное в /api только для вошедших
        elif url.path.startswith("/api/"):
            session = current_session(headers)
            if not session:
                respond(writer, "401 Unauthorized", "text/plain", b"login required")

            elif url.path == "/api/logout" and method == "POST":
                sessions.pop(session, None)
                respond(writer, "200 OK", "text/plain", b"ok",
                        "Set-Cookie: session=; Path=/; Max-Age=0\r\n")

            elif url.path == "/api/nodes":
                data = json.dumps(nodes_snapshot(), ensure_ascii=False).encode()
                respond(writer, "200 OK", "application/json; charset=utf-8", data)

            elif url.path == "/api/presentation" and method == "POST":
                name = query.get("name", [""])[0]
                node = nodes.get(name)
                if not node or not is_online(node) or not node.get("presentation"):
                    respond(writer, "409 Conflict", "text/plain", b"update agent or connect node")
                else:
                    try:
                        command = presentation_command(json.loads(body))
                        queue = node.setdefault("presentations", [])
                        # Ограничиваем очередь и общий объём фотографий в памяти.
                        if len(queue) >= 30 or sum(len(c.get("image", "")) for c in queue) + len(command.get("image", "")) > 8_000_000:
                            respond(writer, "429 Too Many Requests", "text/plain", b"queue full")
                        else:
                            queue.append(command)
                            log_event(f"[show] {name}: в очереди {command['type']}")
                            respond(writer, "200 OK", "text/plain", b"queued")
                    except (ValueError, TypeError):
                        respond(writer, "400 Bad Request", "text/plain", b"invalid URL or photo")

            elif url.path == "/api/interval" and method == "POST":
                # команда с кнопки: ?name=Laptop&value=10
                name = query.get("name", [""])[0]
                value = query.get("value", ["5"])[0]
                if name in nodes and value.isdigit() and 1 <= int(value) <= 60:
                    nodes[name]["interval"] = int(value)
                    log_event(f"[cmd] {name}: интервал {value} с")
                    respond(writer, "200 OK", "text/plain", b"ok")
                else:
                    respond(writer, "400 Bad Request", "text/plain", b"bad request")

            elif url.path == "/api/forget" and method == "POST":
                name = query.get("name", [""])[0]
                if name in nodes and not is_online(nodes[name]) and not control_online(nodes[name]):
                    del nodes[name]
                    log_event(f"[-] {name}: удалён из списка")
                    respond(writer, "200 OK", "text/plain", b"ok")
                else:
                    respond(writer, "400 Bad Request", "text/plain", b"node is online or unknown")

            elif url.path == "/api/command" and method == "POST":
                # Команды питания и изменения режима агента.
                name = query.get("name", [""])[0]
                action = query.get("action", [""])[0]
                node = nodes.get(name, {})
                normal = is_online(node) and action in ("reboot", "shutdown")
                legacy_stop = is_online(node) and action == "stop_agent" and node.get("remote_stop")
                pause = is_online(node) and action == "pause_agent" and node.get("remote_pause")
                resume = node.get("paused") and action == "resume_agent" and node.get("remote_pause")
                if normal or legacy_stop or pause or resume:
                    if node.get("command") != action:
                        node["command"] = action
                        log_event(f"[cmd] {name}: в очереди команда {action}")
                    respond(writer, "200 OK", "text/plain", b"ok")
                else:
                    respond(writer, "400 Bad Request", "text/plain", b"bad request")

            elif url.path == "/api/screen" and method == "GET":
                # ?name=Laptop  -> поток кадров экрана (MJPEG)
                name = query.get("name", [""])[0]
                ch = screens.get(name)
                if ch and is_online(nodes.get(name, {})):
                    await stream_screen(reader, writer, name, ch, peer)
                else:
                    respond(writer, "404 Not Found", "text/plain",
                            b"screen channel is not connected")

            elif url.path == "/api/mouse" and method == "POST":
                # ?name=Laptop&type=click&x=0.5&y=0.3&button=left  (x, y: 0..1)
                name = query.get("name", [""])[0]
                ch = screens.get(name)
                kind = query.get("type", [""])[0]
                button = query.get("button", ["left"])[0]
                try:
                    x = float(query.get("x", ["0"])[0])
                    y = float(query.get("y", ["0"])[0])
                    dy = int(float(query.get("dy", ["0"])[0]))
                except ValueError:
                    ch = None
                if (ch and is_online(nodes.get(name, {})) and ch["viewers"] > 0
                        and kind in ("move", "click", "scroll")
                        and button in ("left", "right", "middle")
                        and 0 <= x <= 1 and 0 <= y <= 1):
                    send_cmd(ch, {"cmd": "mouse", "type": kind, "x": x, "y": y,
                                  "button": button, "dy": max(-20, min(20, dy))})
                    respond(writer, "200 OK", "text/plain", b"ok")
                else:
                    respond(writer, "400 Bad Request", "text/plain", b"bad request")

            elif url.path == "/api/key" and method == "POST":
                # ?name=Laptop&key=a&code=KeyA&ctrl=0&alt=0&shift=0&meta=0
                name = query.get("name", [""])[0]
                ch = screens.get(name)
                key = query.get("key", [""])[0]
                code = query.get("code", [""])[0]
                flags = {m: query.get(m, ["0"])[0] == "1"
                         for m in ("ctrl", "alt", "shift", "meta")}
                valid_key = bool(
                    ch and is_online(nodes.get(name, {})) and ch["viewers"] > 0
                    and (key in NAMED_KEYS or len(key) == 1)
                    and len(code) <= 20 and (code == "" or code.isalnum()))
                if valid_key:
                    # содержимое нажатий в журнал не пишем (там могут быть пароли)
                    send_cmd(ch, {"cmd": "key", "key": key, "code": code, **flags})
                    respond(writer, "200 OK", "text/plain", b"ok")
                else:
                    respond(writer, "400 Bad Request", "text/plain", b"bad request")

            else:
                respond(writer, "404 Not Found", "text/plain", b"not found")
        else:
            respond(writer, "404 Not Found", "text/plain", b"not found")
        await writer.drain()
    except (asyncio.TimeoutError, ConnectionError, FileNotFoundError,
            ValueError, asyncio.IncompleteReadError):
        pass
    finally:
        writer.close()


def local_ipv4_addresses():
    try:
        results = socket.getaddrinfo(socket.gethostname(), None, socket.AF_INET)
    except OSError:
        return []
    return sorted({address[0] for _, _, _, _, address in results
                   if not address[0].startswith("127.") and address[0] != "0.0.0.0"})


async def main():
    agents = await asyncio.start_server(handle_agent, HOST, AGENT_PORT)
    web = await asyncio.start_server(handle_http, HOST, WEB_PORT)
    logger.info(f"Агенты: порт {AGENT_PORT}. Страница: http://localhost:{WEB_PORT}")
    addresses = await asyncio.get_running_loop().run_in_executor(None, local_ipv4_addresses)
    for address in addresses:
        logger.info("Для другого ПК: панель http://%s:%s | адрес сервера в агенте: %s",
                    address, WEB_PORT, address)
    if not addresses:
        logger.info("Сетевой IPv4-адрес не найден. Локальная панель: http://localhost:%s", WEB_PORT)
    if ADMIN_PASSWORD == "admin" or AGENT_TOKEN == "change-me":
        logger.info("ВНИМАНИЕ: пароль или токен по умолчанию, смените их (см. README)")
    logger.info("Остановка: Ctrl+C")
    async with agents, web:
        await asyncio.gather(agents.serve_forever(), web.serve_forever())


if __name__ == "__main__":
    try:
        asyncio.run(main())
    except KeyboardInterrupt:
        logger.info("\nСервер остановлен")
