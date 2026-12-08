CREATE TABLE IF NOT EXISTS qahwa.matchmaking_queue (
    user_id UUID PRIMARY KEY REFERENCES qahwa.users(id) ON DELETE CASCADE,
    game_type SMALLINT NOT NULL CHECK (game_type IN (1, 2)),
    joined_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
);

CREATE INDEX IF NOT EXISTS ix_matchmaking_queue_game_joined
    ON qahwa.matchmaking_queue (game_type, joined_at ASC);

GRANT SELECT, INSERT, UPDATE, DELETE ON TABLE qahwa.matchmaking_queue TO qahwa_app;