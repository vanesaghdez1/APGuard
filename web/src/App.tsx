import { useCallback, useEffect, useRef, useState } from "react";
import { api, isBusy, money, ruleLabel, setReviewer, statusLabel, type Dashboard, type InvoiceRow, type Status } from "./api";
import Review from "./Review";

const FILTERS: { label: string; value: Status | "" }[] = [
  { label: "All", value: "" },
  { label: "On hold", value: "OnHold" },
  { label: "Approved", value: "Approved" },
  { label: "Exported", value: "Exported" },
  { label: "Rejected", value: "Rejected" },
  { label: "Failed", value: "Failed" },
];

const readStored = (key: string) => {
  try {
    return localStorage.getItem(key) ?? "";
  } catch {
    return "";
  }
};

export default function App() {
  const [rows, setRows] = useState<InvoiceRow[]>([]);
  const [dash, setDash] = useState<Dashboard | null>(null);
  const [filter, setFilter] = useState<Status | "">("");
  const [search, setSearch] = useState("");
  const [selectedId, setSelectedId] = useState<number | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [notice, setNotice] = useState<string | null>(null);
  const [uploading, setUploading] = useState(false);
  const [dragging, setDragging] = useState(false);
  const [user, setUser] = useState(() => readStored("apguard.user"));
  const fileInput = useRef<HTMLInputElement>(null);

  useEffect(() => {
    setReviewer(user);
    try {
      localStorage.setItem("apguard.user", user);
    } catch {
      /* storage unavailable */
    }
  }, [user]);

  const refresh = useCallback(async () => {
    try {
      const [list, d] = await Promise.all([api.list(filter, search), api.dashboard()]);
      setRows(list);
      setDash(d);
      setError(null);
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    }
  }, [filter, search]);

  useEffect(() => {
    const t = setTimeout(refresh, search ? 250 : 0);
    return () => clearTimeout(t);
  }, [refresh, search]);

  // Poll only while something is still queued or being read.
  const busy = rows.some((r) => isBusy(r.status));
  useEffect(() => {
    if (!busy) return;
    const t = setInterval(refresh, 2000);
    return () => clearInterval(t);
  }, [busy, refresh]);

  const onFiles = async (list: FileList | File[] | null) => {
    const files = Array.from(list ?? []);
    if (!files.length) return;
    setUploading(true);
    try {
      const { ids } = await api.upload(files);
      setNotice(`${ids.length} invoice${ids.length === 1 ? "" : "s"} uploaded. Reading them now…`);
      await refresh();
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    } finally {
      setUploading(false);
      if (fileInput.current) fileInput.current.value = "";
    }
  };

  const exportAll = async () => {
    try {
      const r = await api.exportApproved();
      setNotice(
        r.failed
          ? `Exported ${r.exported}, ${r.failed} failed: ${r.results.filter((x) => !x.ok).map((x) => `#${x.id} ${x.error}`).join("; ")}`
          : `Exported ${r.exported} approved invoice${r.exported === 1 ? "" : "s"}.`,
      );
      await refresh();
    } catch (e) {
      setError(e instanceof Error ? e.message : String(e));
    }
  };

  const count = (s: Status) => dash?.byStatus.find((x) => x.status === s)?.count ?? 0;
  const total = dash?.byStatus.reduce((n, s) => n + s.count, 0) ?? 0;

  if (selectedId != null)
    return (
      <main>
        <Review id={selectedId} onClose={() => { setSelectedId(null); refresh(); }} onChanged={refresh} />
      </main>
    );

  return (
    <main>
      <header className="top">
        <div>
          <h1>AP Guard</h1>
          <p className="muted">Stops wrong or fraudulent invoices before you pay them.</p>
        </div>
        <label className="reviewer">
          <span className="muted">Reviewer</span>
          <input value={user} onChange={(e) => setUser(e.target.value)} placeholder="Your name" maxLength={100} />
        </label>
      </header>

      <section className="stats">
        <Stat label="Invoices" value={total} />
        <Stat label="Approved / exported" value={count("Approved") + count("Exported")} tone="ok" />
        <Stat label="On hold" value={count("OnHold")} tone="warn" />
        <Stat label="Money stopped" value={money(dash?.totalAtRisk ?? 0)} tone="danger" />
      </section>

      {dash && dash.byRule.length > 0 && (
        <section className="card rules">
          <h3>What was stopped</h3>
          <ul>
            {dash.byRule.map((r) => {
              const pct = dash.totalAtRisk > 0 ? (r.amountAtRisk / dash.totalAtRisk) * 100 : 0;
              return (
                <li key={r.rule}>
                  <span>{ruleLabel(r.rule)} <span className="muted">× {r.count}</span></span>
                  <span className="bar"><span style={{ width: `${Math.max(pct, 2)}%` }} /></span>
                  <strong className="num">{money(r.amountAtRisk)}</strong>
                </li>
              );
            })}
          </ul>
          {dash.extraction && (dash.extraction.inputTokens ?? 0) + (dash.extraction.outputTokens ?? 0) > 0 && (
            <p className="muted small">
              {dash.extraction.processed} read by AI · avg {Math.round(dash.extraction.avgExtractionMs ?? 0).toLocaleString("en-US")} ms ·{" "}
              {((dash.extraction.inputTokens ?? 0) + (dash.extraction.outputTokens ?? 0)).toLocaleString("en-US")} tokens
            </p>
          )}
        </section>
      )}

      <label
        className={`drop ${uploading ? "busy" : ""} ${dragging ? "over" : ""}`}
        onDragOver={(e) => { e.preventDefault(); setDragging(true); }}
        onDragLeave={() => setDragging(false)}
        onDrop={(e) => { e.preventDefault(); setDragging(false); onFiles(e.dataTransfer.files); }}
      >
        <input ref={fileInput} type="file" multiple accept="application/pdf,image/png,image/jpeg,image/webp,image/gif"
          onChange={(e) => onFiles(e.target.files)} />
        {uploading ? "Uploading…" : "Drop invoices here or click to choose (PDF, PNG, JPG · up to 20 MB each)"}
      </label>

      {error && <p className="error" role="alert">{error}</p>}
      {notice && <p className="notice" role="status">{notice} <button className="link" onClick={() => setNotice(null)}>Dismiss</button></p>}

      <div className="toolbar">
        <div className="tabs" role="tablist">
          {FILTERS.map((f) => (
            <button key={f.label} role="tab" aria-selected={filter === f.value} className={filter === f.value ? "on" : ""}
              onClick={() => setFilter(f.value)}>
              {f.label}
            </button>
          ))}
        </div>
        <input className="search" type="search" placeholder="Search vendor, invoice, PO…" value={search}
          onChange={(e) => setSearch(e.target.value)} />
        {count("Approved") > 0 && <button onClick={exportAll}>Export {count("Approved")} approved</button>}
      </div>

      <div className="table-wrap">
        <table>
          <thead>
            <tr>
              <th>Vendor</th>
              <th>Invoice</th>
              <th className="num">Total</th>
              <th>Status</th>
              <th className="num">At risk</th>
            </tr>
          </thead>
          <tbody>
            {rows.map((r) => (
              <tr key={r.id} onClick={() => setSelectedId(r.id)} tabIndex={0}
                onKeyDown={(e) => e.key === "Enter" && setSelectedId(r.id)}>
                <td>{r.vendorName ?? <span className="muted">{r.fileName}</span>}</td>
                <td>{r.invoiceNumber ?? "—"}</td>
                <td className="num">{money(r.total, r.currency)}</td>
                <td><span className={`badge ${r.status}`}>{statusLabel[r.status]}</span></td>
                <td className="num risk-cell">{r.amountAtRisk > 0 ? money(r.amountAtRisk, r.currency) : ""}</td>
              </tr>
            ))}
            {rows.length === 0 && (
              <tr><td colSpan={5} className="muted">{search || filter ? "Nothing matches." : "No invoices yet."}</td></tr>
            )}
          </tbody>
        </table>
      </div>
    </main>
  );
}

function Stat({ label, value, tone }: { label: string; value: string | number; tone?: "ok" | "warn" | "danger" }) {
  return (
    <div className={`stat ${tone ?? ""}`}>
      <span className="muted">{label}</span>
      <strong>{value}</strong>
    </div>
  );
}
