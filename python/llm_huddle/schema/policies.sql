CREATE TABLE IF NOT EXISTS project_approval_policies(project TEXT PRIMARY KEY,value TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS project_approval_policy_versions(policy TEXT NOT NULL,version INTEGER NOT NULL,value TEXT NOT NULL,PRIMARY KEY(policy,version));
CREATE TABLE IF NOT EXISTS project_approval_policy_requests(request TEXT PRIMARY KEY,project TEXT NOT NULL,fingerprint TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS project_automatic_approvals(huddle TEXT NOT NULL,revision INTEGER NOT NULL,policy TEXT NOT NULL,version INTEGER NOT NULL,PRIMARY KEY(huddle,revision));
