#!/usr/bin/env bash
# 把本地 admin 重置为初始状态（密码 Admin@12345 + 首次登录必须改密），用于重复演示强制改密流程。
# 直接写入 SQLite 的 PBKDF2-SHA256 哈希，与 PasswordHasher 保持一致。
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/../.." && pwd)
DB=${DB:-$ROOT/.harness/harness.db}
PASSWORD=${PASSWORD:-Admin@12345}

python3 - "$DB" "$PASSWORD" <<'PY'
import base64, hashlib, os, sqlite3, sys, uuid
db, password = sys.argv[1], sys.argv[2]
salt = os.urandom(16)
hash_bytes = hashlib.pbkdf2_hmac('sha256', password.encode(), salt, 120000, dklen=32)
conn = sqlite3.connect(db)
conn.execute(
    "update ah_users set PasswordHash=?, PasswordSalt=?, PasswordIterations=120000, "
    "MustChangePassword=1, SecurityStamp=?, FailedCount=0, LockoutUntil=NULL where Username='admin'",
    (base64.b64encode(hash_bytes).decode(), base64.b64encode(salt).decode(), uuid.uuid4().hex))
user_id = conn.execute("select Id from ah_users where Username='admin'").fetchone()
if user_id:
    conn.execute("delete from ah_password_history where UserId=?", (user_id[0],))
    conn.execute("delete from ah_auth_sessions where UserId=?", (user_id[0],))
conn.commit()
print(f"admin 已重置为初始密码（首次登录需改密）：{password}")
PY
