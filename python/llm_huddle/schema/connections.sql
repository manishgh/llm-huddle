CREATE TABLE IF NOT EXISTS project_planning_connections(id TEXT PRIMARY KEY,project TEXT NOT NULL,agent TEXT NOT NULL,value TEXT NOT NULL,UNIQUE(project,agent));
CREATE TABLE IF NOT EXISTS project_planning_native_chats(connection TEXT PRIMARY KEY,generation TEXT NOT NULL,claim TEXT NOT NULL,state TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS project_planning_creation_prompts(connection TEXT PRIMARY KEY,generation TEXT NOT NULL,claim TEXT NOT NULL);
CREATE TABLE IF NOT EXISTS project_planning_turns(connection TEXT NOT NULL,generation TEXT NOT NULL,huddle TEXT NOT NULL,revision INTEGER NOT NULL,event INTEGER NOT NULL,claim TEXT UNIQUE NOT NULL,value TEXT NOT NULL,PRIMARY KEY(connection,huddle,revision,event));
