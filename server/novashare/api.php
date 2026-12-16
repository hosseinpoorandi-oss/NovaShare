<?php
/**
 * NovaShare relay API (v1) - store-and-forward for devices that are not on the same local network.
 * Everything that matters (file names, contents, text, device info) is encrypted on the devices with AES-256-GCM
 * before it reaches this server; the server only sees random ids, sizes and timestamps.
 */
declare(strict_types=1);

const NS_VERSION = '1.0';
header('Content-Type: application/json; charset=utf-8');
header('Cache-Control: no-store');

function out(array $d, int $code = 200): never { http_response_code($code); echo json_encode($d); exit; }
function fail(string $err, int $code = 400): never { out(['ok' => false, 'error' => $err], $code); }

$cfgFile = __DIR__ . '/config.php';
if (!is_file($cfgFile)) fail('not_configured', 500);
$cfg = require $cfgFile;
$dataDir = __DIR__ . '/data';

function body(): array {
    $raw = file_get_contents('php://input');
    $j = json_decode($raw === false ? '' : $raw, true);
    return is_array($j) ? $j : [];
}
function db(): PDO {
    global $cfg;
    static $pdo = null;
    if ($pdo === null) {
        $pdo = new PDO("mysql:host={$cfg['db_host']};dbname={$cfg['db_name']};charset=utf8mb4", $cfg['db_user'], $cfg['db_pass'],
            [PDO::ATTR_ERRMODE => PDO::ERRMODE_EXCEPTION, PDO::ATTR_DEFAULT_FETCH_MODE => PDO::FETCH_ASSOC]);
    }
    return $pdo;
}
function ensureSetup(): void {
    global $dataDir;
    if (!is_dir($dataDir)) @mkdir($dataDir, 0755, true);
    $ht = $dataDir . '/.htaccess';
    if (!is_file($ht)) @file_put_contents($ht, "<IfModule mod_authz_core.c>\nRequire all denied\n</IfModule>\n<IfModule !mod_authz_core.c>\nOrder allow,deny\nDeny from all\n</IfModule>\n");
    $flag = $dataDir . '/.schema-2';
    if (is_file($flag)) return;
    db()->exec("CREATE TABLE IF NOT EXISTS ns_devices (
        group_hash CHAR(64) NOT NULL, device_id CHAR(32) NOT NULL, info MEDIUMTEXT NOT NULL, host TINYINT NOT NULL DEFAULT 0,
        last_seen INT NOT NULL, PRIMARY KEY (group_hash, device_id)) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4");
    db()->exec("CREATE TABLE IF NOT EXISTS ns_transfers (
        id CHAR(32) NOT NULL PRIMARY KEY, group_hash CHAR(64) NOT NULL, from_device CHAR(32) NOT NULL, to_device CHAR(32) NOT NULL,
        kind VARCHAR(8) NOT NULL, meta MEDIUMTEXT NOT NULL, size BIGINT NOT NULL, chunks INT NOT NULL, status VARCHAR(12) NOT NULL,
        created INT NOT NULL, KEY idx_inbox (group_hash, to_device, status)) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4");
    db()->exec("CREATE TABLE IF NOT EXISTS ns_receipts (
        id CHAR(32) NOT NULL PRIMARY KEY, group_hash CHAR(64) NOT NULL, from_device CHAR(32) NOT NULL, status VARCHAR(8) NOT NULL DEFAULT 'ok',
        at INT NOT NULL, KEY idx_receipts (group_hash, from_device)) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4");
    @file_put_contents($flag, '1');
}
function groupHash(): string {
    $g = $_SERVER['HTTP_X_NS_GROUP'] ?? ($_GET['group'] ?? '');
    if (!is_string($g) || !preg_match('/^[0-9a-f]{64}$/', $g)) fail('bad_group', 403);
    return hash('sha256', $g);
}
function hex32(string $key, array $src): string {
    $v = $src[$key] ?? '';
    if (!is_string($v) || !preg_match('/^[0-9a-f]{32}$/', $v)) fail('bad_' . $key);
    return $v;
}
function rrmdir(string $dir): void {
    if (!is_dir($dir)) return;
    foreach (scandir($dir) ?: [] as $f) {
        if ($f === '.' || $f === '..') continue;
        $p = $dir . '/' . $f;
        is_dir($p) ? rrmdir($p) : @unlink($p);
    }
    @rmdir($dir);
}
function transferDir(string $id): string { global $dataDir; return $dataDir . '/t/' . $id; }
function getTransfer(string $id, string $gh): array {
    $st = db()->prepare('SELECT * FROM ns_transfers WHERE id=? AND group_hash=?');
    $st->execute([$id, $gh]);
    $t = $st->fetch();
    if (!$t) fail('not_found', 404);
    return $t;
}
function cleanup(): void {
    global $cfg;
    $now = time();
    $st = db()->prepare("SELECT id FROM ns_transfers WHERE (status='ready' AND created < ?) OR (status='uploading' AND created < ?)");
    $st->execute([$now - (int)$cfg['ready_ttl_hours'] * 3600, $now - (int)$cfg['uploading_ttl_hours'] * 3600]);
    foreach ($st->fetchAll() as $r) {
        rrmdir(transferDir($r['id']));
        db()->prepare('DELETE FROM ns_transfers WHERE id=?')->execute([$r['id']]);
    }
    db()->prepare('DELETE FROM ns_devices WHERE last_seen < ?')->execute([$now - 7 * 86400]);
    db()->prepare('DELETE FROM ns_receipts WHERE at < ?')->execute([$now - 14 * 86400]);
}

$action = $_GET['action'] ?? '';
try {
    ensureSetup();
    switch ($action) {
        case 'health': {
            db()->query('SELECT 1');
            $free = @disk_free_space(__DIR__);
            out(['ok' => true, 'version' => NS_VERSION, 'php' => PHP_VERSION, 'free' => $free === false ? 0 : (int)$free,
                 'writable' => is_writable(__DIR__ . '/data')]);
        }

        case 'ping': {
            $gh = groupHash(); $b = body(); $dev = hex32('device', $_GET);
            $info = substr((string)($b['info'] ?? ''), 0, 4000);
            $host = empty($b['host']) ? 0 : 1; $now = time();
            db()->prepare('INSERT INTO ns_devices (group_hash, device_id, info, host, last_seen) VALUES (?,?,?,?,?)
                           ON DUPLICATE KEY UPDATE info=VALUES(info), host=VALUES(host), last_seen=VALUES(last_seen)')
                ->execute([$gh, $dev, $info, $host, $now]);
            $st = db()->prepare('SELECT device_id, info, host, last_seen FROM ns_devices WHERE group_hash=? AND device_id<>? AND last_seen>?');
            $st->execute([$gh, $dev, $now - 300]);
            $list = [];
            foreach ($st->fetchAll() as $r) $list[] = ['device' => $r['device_id'], 'info' => $r['info'], 'host' => (int)$r['host'], 'age' => $now - (int)$r['last_seen']];
            if (random_int(1, 20) === 1) cleanup();
            out(['ok' => true, 'devices' => $list]);
        }

        case 'send_init': {
            global $cfg;
            $gh = groupHash(); $b = body();
            $from = hex32('from', $b); $to = hex32('to', $b);
            $kind = ($b['kind'] ?? '') === 'text' ? 'text' : 'file';
            $size = (int)($b['size'] ?? -1); $chunks = (int)($b['chunks'] ?? -1);
            if ($size < 0 || $chunks < 0 || $chunks > 100000) fail('bad_size');
            if ($size > (int)$cfg['max_file_bytes']) fail('too_large');
            $st = db()->prepare("SELECT COALESCE(SUM(size),0) FROM ns_transfers WHERE group_hash=?"); $st->execute([$gh]);
            if ((int)$st->fetchColumn() + $size > (int)$cfg['group_quota_bytes']) fail('quota', 507);
            $tot = (int)db()->query('SELECT COALESCE(SUM(size),0) FROM ns_transfers')->fetchColumn();
            if ($tot + $size > (int)$cfg['total_quota_bytes']) fail('quota', 507);
            $id = bin2hex(random_bytes(16));
            db()->prepare("INSERT INTO ns_transfers (id, group_hash, from_device, to_device, kind, meta, size, chunks, status, created) VALUES (?,?,?,?,?,?,?,?, 'uploading', ?)")
                ->execute([$id, $gh, $from, $to, $kind, '', $size, $chunks, time()]);
            @mkdir(transferDir($id), 0755, true);
            out(['ok' => true, 'id' => $id]);
        }

        case 'send_chunk': {
            @set_time_limit(0);
            $gh = groupHash(); $id = hex32('id', $_GET); $n = (int)($_GET['n'] ?? -1);
            $t = getTransfer($id, $gh);
            if ($t['status'] !== 'uploading') fail('bad_state', 409);
            if ($n < 0 || $n >= (int)$t['chunks']) fail('bad_chunk');
            $max = 16 * 1024 * 1024;
            $path = transferDir($id) . '/' . $n . '.bin';
            $tmp = $path . '.tmp';
            $in = fopen('php://input', 'rb'); $outf = fopen($tmp, 'wb');
            if (!$in || !$outf) fail('io_error', 500);
            $len = stream_copy_to_stream($in, $outf, $max + 1);
            fclose($in); fclose($outf);
            if ($len === false || $len > $max || $len < 28) { @unlink($tmp); fail('bad_chunk_size'); }
            rename($tmp, $path);
            out(['ok' => true]);
        }

        case 'send_done': {
            $gh = groupHash(); $b = body(); $id = hex32('id', $b);
            $t = getTransfer($id, $gh);
            if ($t['status'] !== 'uploading') fail('bad_state', 409);
            for ($i = 0; $i < (int)$t['chunks']; $i++)
                if (!is_file(transferDir($id) . '/' . $i . '.bin')) fail('incomplete');
            $meta = substr((string)($b['meta'] ?? ''), 0, 12000);
            if ($meta === '') fail('no_meta');
            db()->prepare("UPDATE ns_transfers SET meta=?, status='ready' WHERE id=?")->execute([$meta, $id]);
            out(['ok' => true]);
        }

        case 'inbox': {
            $gh = groupHash(); $dev = hex32('device', $_GET);
            $st = db()->prepare("SELECT id, from_device, kind, meta, size, chunks FROM ns_transfers WHERE group_hash=? AND to_device=? AND status='ready' ORDER BY created LIMIT 20");
            $st->execute([$gh, $dev]);
            $items = [];
            foreach ($st->fetchAll() as $r)
                $items[] = ['id' => $r['id'], 'from' => $r['from_device'], 'kind' => $r['kind'], 'meta' => $r['meta'], 'size' => (int)$r['size'], 'chunks' => (int)$r['chunks']];
            out(['ok' => true, 'items' => $items]);
        }

        case 'get_chunk': {
            @set_time_limit(0);
            $gh = groupHash(); $id = hex32('id', $_GET); $dev = hex32('device', $_GET); $n = (int)($_GET['n'] ?? -1);
            $t = getTransfer($id, $gh);
            if ($t['status'] !== 'ready' || $t['to_device'] !== $dev) fail('forbidden', 403);
            $path = transferDir($id) . '/' . $n . '.bin';
            if ($n < 0 || !is_file($path)) fail('not_found', 404);
            header('Content-Type: application/octet-stream');
            header('Content-Length: ' . filesize($path));
            readfile($path);
            exit;
        }

        case 'ack': {
            $gh = groupHash(); $b = body(); $id = hex32('id', $b); $dev = hex32('device', $b);
            $t = getTransfer($id, $gh);
            if ($t['to_device'] !== $dev) fail('forbidden', 403);
            $status = !empty($b['declined']) ? 'declined' : 'ok';
            db()->prepare('INSERT INTO ns_receipts (id, group_hash, from_device, status, at) VALUES (?,?,?,?,?)
                           ON DUPLICATE KEY UPDATE status=VALUES(status), at=VALUES(at)')->execute([$id, $gh, $t['from_device'], $status, time()]);
            rrmdir(transferDir($id));
            db()->prepare('DELETE FROM ns_transfers WHERE id=?')->execute([$id]);
            out(['ok' => true]);
        }

        case 'receipts': {
            $gh = groupHash(); $dev = hex32('device', $_GET);
            $st = db()->prepare('SELECT id, status, at FROM ns_receipts WHERE group_hash=? AND from_device=?');
            $st->execute([$gh, $dev]);
            $rows = $st->fetchAll();
            if ($rows) {
                $ids = array_column($rows, 'id');
                $in = implode(',', array_fill(0, count($ids), '?'));
                db()->prepare("DELETE FROM ns_receipts WHERE id IN ($in)")->execute($ids);
            }
            $items = [];
            foreach ($rows as $r) $items[] = ['id' => $r['id'], 'status' => $r['status'], 'at' => (int)$r['at']];
            out(['ok' => true, 'items' => $items]);
        }

        case 'usage': {
            global $cfg;
            $gh = groupHash();
            $st = db()->prepare('SELECT COUNT(*) AS c, COALESCE(SUM(size),0) AS b FROM ns_transfers WHERE group_hash=?');
            $st->execute([$gh]);
            $g = $st->fetch();
            $tot = (int)db()->query('SELECT COALESCE(SUM(size),0) FROM ns_transfers')->fetchColumn();
            $st = db()->prepare('SELECT COUNT(*) FROM ns_devices WHERE group_hash=? AND last_seen>?');
            $st->execute([$gh, time() - 60]);
            $free = @disk_free_space(__DIR__);
            out(['ok' => true, 'group_files' => (int)$g['c'], 'group_bytes' => (int)$g['b'], 'group_quota' => (int)$cfg['group_quota_bytes'],
                 'total_bytes' => $tot, 'total_quota' => (int)$cfg['total_quota_bytes'], 'free' => $free === false ? 0 : (int)$free,
                 'devices_online' => (int)$st->fetchColumn(), 'ttl_hours' => (int)$cfg['ready_ttl_hours']]);
        }

        case 'purge': {
            $gh = groupHash();
            $st = db()->prepare('SELECT id FROM ns_transfers WHERE group_hash=?');
            $st->execute([$gh]);
            $n = 0;
            foreach ($st->fetchAll() as $r) {
                rrmdir(transferDir($r['id']));
                db()->prepare('DELETE FROM ns_transfers WHERE id=?')->execute([$r['id']]);
                $n++;
            }
            out(['ok' => true, 'deleted' => $n]);
        }

        case 'cron': {
            global $cfg;
            if (!hash_equals((string)$cfg['cron_key'], (string)($_GET['key'] ?? ''))) fail('forbidden', 403);
            cleanup();
            out(['ok' => true]);
        }

        default:
            fail('unknown_action', 404);
    }
} catch (Throwable $e) {
    error_log('NovaShare API: ' . $e->getMessage());
    fail('server_error', 500);
}
