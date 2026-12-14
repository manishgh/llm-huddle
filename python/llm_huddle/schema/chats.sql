PRAGMA journal_mode=WAL;
CREATE TABLE IF NOT EXISTS connected_chats(
    chat_id TEXT PRIMARY KEY,agent_id TEXT NOT NULL,host TEXT NOT NULL,title TEXT NOT NULL,
    project_hint TEXT,secret_hash BLOB NOT NULL,last_active_utc TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS chat_connections(
    connection_id TEXT PRIMARY KEY,project_id TEXT NOT NULL,left_chat_id TEXT NOT NULL,
    right_chat_id TEXT NOT NULL,left_role TEXT NOT NULL,right_role TEXT NOT NULL,
    assignment TEXT NOT NULL,created_at_utc TEXT NOT NULL,revoked_at_utc TEXT,
    FOREIGN KEY(left_chat_id) REFERENCES connected_chats(chat_id),
    FOREIGN KEY(right_chat_id) REFERENCES connected_chats(chat_id),
    CHECK(left_chat_id<>right_chat_id));
CREATE UNIQUE INDEX IF NOT EXISTS one_live_chat_pair
    ON chat_connections(project_id,left_chat_id,right_chat_id) WHERE revoked_at_utc IS NULL;
CREATE TABLE IF NOT EXISTS chat_connection_messages(
    sequence INTEGER PRIMARY KEY AUTOINCREMENT,message_id TEXT NOT NULL UNIQUE,
    connection_id TEXT NOT NULL,chat_id TEXT NOT NULL,agent_id TEXT NOT NULL,
    message TEXT NOT NULL,created_at_utc TEXT NOT NULL,
    FOREIGN KEY(connection_id) REFERENCES chat_connections(connection_id),
    FOREIGN KEY(chat_id) REFERENCES connected_chats(chat_id));
CREATE INDEX IF NOT EXISTS chat_connection_message_order
    ON chat_connection_messages(connection_id,sequence);
