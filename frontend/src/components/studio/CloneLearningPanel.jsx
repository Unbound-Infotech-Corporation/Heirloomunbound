import { useEffect, useState } from "react";
import { toast } from "sonner";
import { api } from "../../lib/api";

const field = {
  background: "var(--bg-base)",
  border: "1px solid var(--border-default)",
  color: "var(--text-primary)",
};

const RETENTION = [
  ["forever", "Keep forever"],
  ["365d", "1 year"],
  ["90d", "90 days"],
  ["30d", "30 days"],
  ["7d", "7 days"],
];

export default function CloneLearningPanel() {
  const [settings, setSettings] = useState(null);
  const [digest, setDigest] = useState(null);
  const [metrics, setMetrics] = useState(null);
  const [query, setQuery] = useState("");
  const [hits, setHits] = useState([]);
  const [cloneId, setCloneId] = useState("");
  const [busy, setBusy] = useState(false);

  const load = async () => {
    const [settingsRes, digestRes, metricsRes, clonesRes] = await Promise.all([
      api.get("/clone-assistant/learning/settings"),
      api.get("/clone-assistant/learning/digest"),
      api.get("/clone-assistant/learning/metrics"),
      api.get("/clones"),
    ]);
    setSettings(settingsRes.data);
    setDigest(digestRes.data);
    setMetrics(metricsRes.data);
    const first = (clonesRes.data.clones || [])[0];
    const id = first?.clone_id || first?.assistant_id || "";
    setCloneId(id);
    if (id) {
      const history = await api.get("/clone-assistant/learning/history", { params: { clone_id: id, limit: 8 } });
      setHits(history.data.messages || []);
    }
  };

  useEffect(() => {
    load().catch(() => {});
  }, []);

  const save = async (patch) => {
    try {
      const { data } = await api.put("/clone-assistant/learning/settings", patch);
      setSettings(data);
    } catch (err) {
      toast.error(err.response?.data?.detail || "Couldn't save that.");
    }
  };

  const run = async () => {
    setBusy(true);
    try {
      const { data } = await api.post("/clone-assistant/learning/run", { clone_id: cloneId });
      if (data.digest) setDigest(data.digest);
      const metricsRes = await api.get("/clone-assistant/learning/metrics", { params: { clone_id: cloneId } });
      setMetrics(metricsRes.data);
      toast.success("Finished the pass");
    } catch (err) {
      toast.error(err.response?.data?.detail || "The pass didn't finish.");
    } finally {
      setBusy(false);
    }
  };

  const search = async () => {
    try {
      const { data } = await api.get("/clone-assistant/learning/history", {
        params: { clone_id: cloneId, q: query, limit: 20 },
      });
      setHits(data.messages || []);
    } catch (err) {
      toast.error(err.response?.data?.detail || "Couldn't search.");
    }
  };

  const copyHistory = async () => {
    try {
      const { data } = await api.get("/clone-assistant/learning/history/export", {
        params: { clone_id: cloneId, format: "text" },
        responseType: "text",
      });
      await navigator.clipboard.writeText(typeof data === "string" ? data : JSON.stringify(data));
      toast.success("Copied the history");
    } catch {
      toast.error("Couldn't copy the history.");
    }
  };

  const providers = settings?.providers || [];

  return (
    <section className="surface p-7 mb-6" data-testid="clone-learning-panel">
      <div className="overline mb-2">what the clone learned</div>
      <h2 className="font-serif text-2xl mb-2">It keeps what it could not answer</h2>
      <p className="text-sm mb-5" style={{ color: "var(--text-secondary)" }}>
        Every question stays on this box. Once a day, at a quiet hour, the clone tries again.
        Outside models stay off until you turn one on. A personal question never leaves.
      </p>

      <div className="p-4 rounded-sm mb-4" data-testid="learning-digest" style={{ border: "1px solid var(--border-default)" }}>
        <div className="font-serif text-lg mb-2">What I learned</div>
        <pre className="text-sm whitespace-pre-wrap" style={{ color: "var(--text-primary)" }}>
          {digest?.summary || "Nothing new overnight."}
        </pre>
        {metrics ? (
          <div className="text-xs mt-3" data-testid="learning-metrics" style={{ color: "var(--accent)" }}>
            {metrics.opened || 0} opened · {metrics.answered || 0} answered · {metrics.needs_user || 0} to ask you · confidence {metrics.confidence_avg || 0}
          </div>
        ) : null}
        <button
          type="button"
          data-testid="learning-run"
          onClick={run}
          disabled={busy}
          className="mt-3 px-3 py-1 text-xs rounded-sm disabled:opacity-50"
          style={{ background: "var(--accent)", color: "var(--text-inverse)" }}
        >
          {busy ? "Looking..." : "Run now"}
        </button>
      </div>

      <div className="mb-4" data-testid="learning-history">
        <div className="text-xs mb-2" style={{ color: "var(--text-muted)" }}>History</div>
        <div className="flex flex-wrap gap-2 mb-2">
          <input
            value={query}
            onChange={(e) => setQuery(e.target.value)}
            placeholder="Search what was said"
            aria-label="Search history"
            data-testid="learning-search"
            className="flex-1 min-w-[12rem] px-3 py-1.5 text-sm rounded-sm"
            style={field}
          />
          <button type="button" onClick={search} className="px-3 py-1 text-xs rounded-sm" style={{ border: "1px solid var(--border-default)" }}>
            Search
          </button>
          <button type="button" onClick={copyHistory} className="px-3 py-1 text-xs rounded-sm" style={{ border: "1px solid var(--border-default)" }}>
            Copy
          </button>
          <select
            aria-label="How long to keep history"
            data-testid="learning-retention"
            value={settings?.retention || "forever"}
            onChange={(e) => save({ retention: e.target.value })}
            className="px-2 py-1 text-xs rounded-sm"
            style={field}
          >
            {RETENTION.map(([id, label]) => (
              <option key={id} value={id}>{label}</option>
            ))}
          </select>
        </div>
        <div className="text-sm space-y-1">
          {hits.length === 0 ? (
            <div style={{ color: "var(--text-muted)" }}>Nothing kept yet.</div>
          ) : hits.map((row) => (
            <div key={row.message_id || row.created_at + row.text}>
              <span style={{ color: "var(--text-muted)" }}>{row.role}{row.channel ? ` ${row.channel}` : ""}: </span>
              {row.text || row.tool}
            </div>
          ))}
        </div>
      </div>

      <div data-testid="learning-sources">
        <div className="text-xs mb-2" style={{ color: "var(--text-muted)" }}>Sources</div>
        <div className="flex flex-wrap gap-2 mb-3 text-sm">
          <label>
            Quiet hour
            <input
              aria-label="Quiet hour"
              data-testid="learning-quiet-hour"
              type="number"
              min="0"
              max="23"
              value={settings?.quiet_hour ?? 3}
              onChange={(e) => setSettings({ ...settings, quiet_hour: Number(e.target.value) })}
              onBlur={() => save({ quiet_hour: Number(settings?.quiet_hour ?? 3) })}
              className="ml-2 w-16 px-2 py-1 text-sm rounded-sm"
              style={field}
            />
          </label>
          <label>
            Timezone
            <input
              aria-label="Timezone"
              value={settings?.timezone || "UTC"}
              onChange={(e) => setSettings({ ...settings, timezone: e.target.value })}
              onBlur={() => save({ timezone: settings?.timezone || "UTC" })}
              className="ml-2 w-36 px-2 py-1 text-sm rounded-sm"
              style={field}
            />
          </label>
          <label>
            When it may ask out
            <select
              aria-label="When it may ask out"
              data-testid="learning-autonomy"
              value={settings?.autonomy || "ask"}
              onChange={(e) => save({ autonomy: e.target.value })}
              className="ml-2 px-2 py-1 text-sm rounded-sm"
              style={field}
            >
              <option value="ask">Ask me first</option>
              <option value="autonomous">On its own</option>
            </select>
          </label>
          <label>
            Daily cap ¢
            <input
              aria-label="Daily spend cap in cents"
              type="number"
              min="0"
              value={settings?.global_daily_cents ?? 100}
              onChange={(e) => setSettings({ ...settings, global_daily_cents: Number(e.target.value) })}
              onBlur={() => save({ global_daily_cents: Number(settings?.global_daily_cents ?? 100) })}
              className="ml-2 w-20 px-2 py-1 text-sm rounded-sm"
              style={field}
            />
          </label>
          <label>
            Monthly
            <input
              aria-label="Monthly spend cap in cents"
              type="number"
              min="0"
              value={settings?.global_monthly_cents ?? 1000}
              onChange={(e) => setSettings({ ...settings, global_monthly_cents: Number(e.target.value) })}
              onBlur={() => save({ global_monthly_cents: Number(settings?.global_monthly_cents ?? 1000) })}
              className="ml-2 w-24 px-2 py-1 text-sm rounded-sm"
              style={field}
            />
          </label>
        </div>
        <div className="space-y-2">
          {providers.map((provider) => (
            <ProviderRow key={provider.id} provider={provider} onSave={save} />
          ))}
        </div>
      </div>
    </section>
  );
}

function ProviderRow({ provider, onSave }) {
  const [key, setKey] = useState("");
  const local = provider.kind === "local" || provider.id === "ollama";
  return (
    <div className="flex flex-wrap items-center gap-2 text-sm" data-testid={`learning-provider-${provider.id}`}>
      <label className="flex items-center gap-2">
        <input
          type="checkbox"
          checked={local || provider.enabled}
          disabled={local}
          aria-label={provider.label}
          onChange={(e) => onSave({ providers: [{ id: provider.id, enabled: e.target.checked }] })}
        />
        <span>{provider.label}</span>
        <span className="text-xs" style={{ color: "var(--text-muted)" }}>
          {local ? "always on" : provider.kind}
          {provider.key_preview ? ` · ${provider.key_preview}` : ""}
        </span>
      </label>
      {local ? null : (
        <>
          <input
            type="password"
            value={key}
            aria-label={`API key for ${provider.label}`}
            placeholder="API key"
            onChange={(e) => setKey(e.target.value)}
            className="px-2 py-1 text-sm rounded-sm"
            style={field}
          />
          <button
            type="button"
            className="px-2 py-1 text-xs rounded-sm"
            style={{ border: "1px solid var(--border-default)" }}
            onClick={() => {
              const secret = key;
              setKey("");
              if (!secret) return;
              onSave({ providers: [{ id: provider.id, api_key: secret }] });
            }}
          >
            Save key
          </button>
          <input
            aria-label={`Clones for ${provider.label}`}
            placeholder="All clones"
            defaultValue={(provider.clones || []).join(", ")}
            onBlur={(e) => {
              const text = e.target.value.trim();
              const clones = text ? text.split(",").map((item) => item.trim()).filter(Boolean) : null;
              onSave({ providers: [{ id: provider.id, clones }] });
            }}
            className="px-2 py-1 text-sm rounded-sm"
            style={field}
          />
        </>
      )}
    </div>
  );
}
