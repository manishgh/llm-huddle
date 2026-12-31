CREATE TABLE IF NOT EXISTS native_destinations(project TEXT NOT NULL,huddle TEXT NOT NULL,agent TEXT NOT NULL,
    value TEXT NOT NULL,generation TEXT NOT NULL,PRIMARY KEY(project,huddle,agent));
CREATE TABLE IF NOT EXISTS native_destination_requests(request TEXT PRIMARY KEY,fingerprint TEXT NOT NULL,value TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS native_dispatches(project TEXT NOT NULL,huddle TEXT NOT NULL,agent TEXT NOT NULL,
    revision INTEGER NOT NULL,generation TEXT NOT NULL,status TEXT NOT NULL,PRIMARY KEY(project,huddle,agent,revision));
CREATE TABLE IF NOT EXISTS native_delivery_receipts(project TEXT NOT NULL,huddle TEXT NOT NULL,agent TEXT NOT NULL,
    revision INTEGER NOT NULL,generation TEXT NOT NULL,value TEXT NOT NULL,PRIMARY KEY(project,huddle,agent,revision));
CREATE TABLE IF NOT EXISTS native_project_destination_versions(sequence INTEGER PRIMARY KEY AUTOINCREMENT,
    project TEXT NOT NULL,agent TEXT NOT NULL,created_ticks INTEGER NOT NULL,value TEXT,request TEXT UNIQUE NOT NULL,fingerprint TEXT NOT NULL);
CREATE INDEX IF NOT EXISTS native_project_destination_lookup ON native_project_destination_versions(project,agent,created_ticks,sequence);
CREATE TABLE IF NOT EXISTS project_working_folders(project TEXT PRIMARY KEY,workspace_path TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS codex_progress_permissions(project TEXT NOT NULL,agent TEXT NOT NULL,folder_key TEXT NOT NULL,
    folder TEXT NOT NULL,enabled INTEGER NOT NULL,PRIMARY KEY(project,agent,folder_key));
CREATE TABLE IF NOT EXISTS native_followup_dispatches(project TEXT NOT NULL,huddle TEXT NOT NULL,agent TEXT NOT NULL,
    revision INTEGER NOT NULL,target_sequence INTEGER NOT NULL,generation TEXT NOT NULL DEFAULT '',status TEXT NOT NULL DEFAULT '',value TEXT NOT NULL,
    PRIMARY KEY(project,huddle,agent,revision,target_sequence));
CREATE TABLE IF NOT EXISTS project_workspace_modes(project TEXT PRIMARY KEY,mode TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS waiting_prompts(request TEXT PRIMARY KEY,value TEXT);
