using System.Globalization;
using LLMSurvivingProxyAgent.Core;
using Microsoft.Data.Sqlite;

namespace LLMSurvivingProxyAgent.Agent;

public sealed class SqliteAgentTeamStore(string connectionString) : IAgentTeamStore
{
    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS agent_team_status (
                team_id TEXT NOT NULL COLLATE NOCASE,
                agent_id TEXT NOT NULL COLLATE NOCASE,
                session_name TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                has_fresh_snapshot INTEGER NOT NULL,
                current_sector INTEGER NULL,
                turns INTEGER NULL,
                credits INTEGER NULL,
                active_goal TEXT NULL,
                PRIMARY KEY (team_id, agent_id)
            );
            CREATE INDEX IF NOT EXISTS ix_agent_team_status_updated
                ON agent_team_status(team_id, updated_at);
            CREATE TABLE IF NOT EXISTS agent_team_messages (
                message_id INTEGER PRIMARY KEY AUTOINCREMENT,
                team_id TEXT NOT NULL COLLATE NOCASE,
                from_agent_id TEXT NOT NULL COLLATE NOCASE,
                to_agent_id TEXT NULL COLLATE NOCASE,
                kind TEXT NOT NULL,
                body TEXT NOT NULL,
                sent_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_agent_team_messages_team
                ON agent_team_messages(team_id, message_id);
            CREATE TABLE IF NOT EXISTS comms_lines (
                line_id INTEGER PRIMARY KEY AUTOINCREMENT,
                team_id TEXT NOT NULL COLLATE NOCASE,
                said_at TEXT NOT NULL,
                channel TEXT NOT NULL,
                speaker TEXT NOT NULL COLLATE NOCASE,
                text TEXT NOT NULL,
                heard_by TEXT NOT NULL COLLATE NOCASE
            );
            CREATE INDEX IF NOT EXISTS ix_comms_lines_team ON comms_lines(team_id, line_id);
            CREATE TABLE IF NOT EXISTS comms_notes (
                team_id TEXT NOT NULL COLLATE NOCASE,
                agent_id TEXT NOT NULL COLLATE NOCASE,
                about TEXT NOT NULL COLLATE NOCASE,
                note TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (team_id, agent_id, about)
            );
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<long> PostMessageAsync(
        string teamId,
        string fromAgentId,
        string? toAgentId,
        string kind,
        string body,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fromAgentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(body);
        if (teamId.Length > 64 || fromAgentId.Length > 64 || toAgentId is { Length: > 64 } || kind.Length > 64 || body.Length > 4000)
        {
            throw new ArgumentException("A team message exceeds its field limits.");
        }

        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO agent_team_messages (team_id, from_agent_id, to_agent_id, kind, body, sent_at)
            VALUES ($teamId, $from, $to, $kind, $body, $sentAt);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$teamId", teamId);
        command.Parameters.AddWithValue("$from", fromAgentId);
        command.Parameters.AddWithValue("$to", (object?)toAgentId ?? DBNull.Value);
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$body", body);
        command.Parameters.AddWithValue("$sentAt", DateTimeOffset.UtcNow.ToString("O"));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyList<AgentTeamMessage>> GetMessagesAsync(
        string teamId,
        long afterId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamId);
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT message_id, team_id, from_agent_id, to_agent_id, kind, body, sent_at
            FROM agent_team_messages
            WHERE team_id = $teamId AND message_id > $afterId
            ORDER BY message_id
            LIMIT 500;
            """;
        command.Parameters.AddWithValue("$teamId", teamId);
        command.Parameters.AddWithValue("$afterId", afterId);
        return await ReadMessagesAsync(command, cancellationToken);
    }

    public async Task<IReadOnlyList<AgentTeamMessage>> GetOtherTeamsMessagesAsync(
        string teamId,
        string kind,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamId);
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT message_id, team_id, from_agent_id, to_agent_id, kind, body, sent_at
            FROM agent_team_messages
            WHERE team_id <> $teamId AND kind = $kind
            ORDER BY message_id;
            """;
        command.Parameters.AddWithValue("$teamId", teamId);
        command.Parameters.AddWithValue("$kind", kind);
        return await ReadMessagesAsync(command, cancellationToken);
    }

    private static async Task<IReadOnlyList<AgentTeamMessage>> ReadMessagesAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        var messages = new List<AgentTeamMessage>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            messages.Add(new AgentTeamMessage(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                DateTimeOffset.Parse(reader.GetString(6), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }
        return messages;
    }

    public async Task<bool> RecordCommsLineAsync(string teamId, CommsLine line, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamId);
        ArgumentNullException.ThrowIfNull(line);
        if (teamId.Length > 64 || line.Speaker.Length is 0 or > 64 || line.HeardBy.Length > 64 || line.Text.Length is 0 or > 400)
        {
            throw new ArgumentException("A comms line exceeds its field limits.", nameof(line));
        }
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        // One statement, so two members recording the same line at once still keep it once. A speaker may be known by the
        // full name to one member and by the game's short name to another.
        command.CommandText = """
            INSERT INTO comms_lines (team_id, said_at, channel, speaker, text, heard_by)
            SELECT $team, $at, $channel, $speaker, $text, $heardBy
            WHERE NOT EXISTS (
                SELECT 1 FROM comms_lines
                WHERE team_id = $team AND channel = $channel AND text = $text
                  AND said_at > $from AND said_at < $to
                  AND ($channel <> 'hail' OR heard_by = $heardBy)
                  AND (substr(speaker, 1, length($speaker)) = $speaker COLLATE NOCASE
                       OR substr($speaker, 1, length(speaker)) = speaker COLLATE NOCASE));
            """;
        DateTimeOffset at = line.At.ToUniversalTime();
        command.Parameters.AddWithValue("$team", teamId);
        command.Parameters.AddWithValue("$at", at.ToString("O"));
        command.Parameters.AddWithValue("$from", at.AddSeconds(-90).ToString("O"));
        command.Parameters.AddWithValue("$to", at.AddSeconds(90).ToString("O"));
        command.Parameters.AddWithValue("$channel", line.Channel);
        command.Parameters.AddWithValue("$speaker", line.Speaker);
        command.Parameters.AddWithValue("$text", line.Text);
        command.Parameters.AddWithValue("$heardBy", line.HeardBy);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    public async Task<IReadOnlyList<CommsLine>> GetCommsLinesAsync(
        string teamId,
        long afterId,
        int limit,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamId);
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT line_id, said_at, channel, speaker, text, heard_by
            FROM comms_lines
            WHERE team_id = $team AND line_id > $after
            ORDER BY line_id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$team", teamId);
        command.Parameters.AddWithValue("$after", afterId);
        command.Parameters.AddWithValue("$limit", limit);
        var lines = new List<CommsLine>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            lines.Add(new CommsLine(
                reader.GetInt64(0),
                DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5)));
        }
        lines.Reverse();
        return lines;
    }

    public async Task SaveCommsNoteAsync(string teamId, string agentId, CommsNote note, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(note);
        if (note.About.Length is 0 or > 64 || note.Note.Length is 0 or > 400)
        {
            throw new ArgumentException("A comms note exceeds its field limits.", nameof(note));
        }
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO comms_notes (team_id, agent_id, about, note, updated_at)
            VALUES ($team, $agent, $about, $note, $at)
            ON CONFLICT(team_id, agent_id, about) DO UPDATE SET note = excluded.note, updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$team", teamId);
        command.Parameters.AddWithValue("$agent", agentId);
        command.Parameters.AddWithValue("$about", note.About);
        command.Parameters.AddWithValue("$note", note.Note);
        command.Parameters.AddWithValue("$at", note.UpdatedAt.ToUniversalTime().ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<CommsNote>> GetCommsNotesAsync(
        string teamId,
        string agentId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT about, note, updated_at FROM comms_notes
            WHERE team_id = $team AND agent_id = $agent
            ORDER BY updated_at DESC
            LIMIT 200;
            """;
        command.Parameters.AddWithValue("$team", teamId);
        command.Parameters.AddWithValue("$agent", agentId);
        var notes = new List<CommsNote>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            notes.Add(new CommsNote(reader.GetString(0), reader.GetString(1),
                DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        }
        return notes;
    }

    public async Task UpsertStatusAsync(
        AgentTeamStatus status,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentException.ThrowIfNullOrWhiteSpace(status.TeamId);
        ArgumentException.ThrowIfNullOrWhiteSpace(status.AgentId);
        if (status.TeamId.Length > 64 || status.AgentId.Length > 64)
        {
            throw new ArgumentException("Team and agent IDs must be at most 64 characters.", nameof(status));
        }

        if (status.ActiveGoal is { Length: > 500 })
        {
            throw new ArgumentException("The active team goal must be at most 500 characters.", nameof(status));
        }

        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO agent_team_status (
                team_id, agent_id, session_name, updated_at, has_fresh_snapshot,
                current_sector, turns, credits, active_goal
            ) VALUES (
                $teamId, $agentId, $sessionName, $updatedAt, $hasFreshSnapshot,
                $currentSector, $turns, $credits, $activeGoal
            )
            ON CONFLICT(team_id, agent_id) DO UPDATE SET
                session_name = excluded.session_name,
                updated_at = excluded.updated_at,
                has_fresh_snapshot = excluded.has_fresh_snapshot,
                current_sector = excluded.current_sector,
                turns = excluded.turns,
                credits = excluded.credits,
                active_goal = excluded.active_goal;
            """;
        command.Parameters.AddWithValue("$teamId", status.TeamId);
        command.Parameters.AddWithValue("$agentId", status.AgentId);
        command.Parameters.AddWithValue("$sessionName", status.SessionName);
        command.Parameters.AddWithValue("$updatedAt", status.UpdatedAt.ToUniversalTime().ToString("O"));
        command.Parameters.AddWithValue("$hasFreshSnapshot", status.HasFreshSnapshot);
        command.Parameters.AddWithValue("$currentSector", (object?)status.CurrentSector ?? DBNull.Value);
        command.Parameters.AddWithValue("$turns", (object?)status.Turns ?? DBNull.Value);
        command.Parameters.AddWithValue("$credits", (object?)status.Credits ?? DBNull.Value);
        command.Parameters.AddWithValue("$activeGoal", (object?)status.ActiveGoal ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AgentTeamStatus>> GetRecentTeamMembersAsync(
        string teamId,
        string excludingAgentId,
        DateTimeOffset updatedSince,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(teamId);
        ArgumentException.ThrowIfNullOrWhiteSpace(excludingAgentId);
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var command = connection.CreateCommand();
        command.CommandText = """
            SELECT team_id, agent_id, session_name, updated_at, has_fresh_snapshot,
                   current_sector, turns, credits, active_goal
            FROM agent_team_status
            WHERE team_id = $teamId
              AND agent_id <> $excludingAgentId
              AND updated_at >= $updatedSince
            ORDER BY updated_at DESC
            LIMIT 16;
            """;
        command.Parameters.AddWithValue("$teamId", teamId);
        command.Parameters.AddWithValue("$excludingAgentId", excludingAgentId);
        command.Parameters.AddWithValue("$updatedSince", updatedSince.ToUniversalTime().ToString("O"));

        var statuses = new List<AgentTeamStatus>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            statuses.Add(new AgentTeamStatus(
                reader.GetString(0),
                reader.GetString(1),
                reader.GetString(2),
                DateTimeOffset.Parse(
                    reader.GetString(3),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind),
                reader.GetBoolean(4),
                reader.IsDBNull(5) ? null : reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetInt32(6),
                reader.IsDBNull(7) ? null : reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetString(8)));
        }

        return statuses;
    }
}
