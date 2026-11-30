"use client";

import Link from "next/link";
import { FormEvent, useCallback, useEffect, useMemo, useState } from "react";
import BulkSimImport from "./BulkSimImport";

type Sim = {
  id: number;
  operator: string;
  phoneNumber: string;
  iccid: string;
  planType: string;
  monthlyCost: number;
  contractStart?: string | null;
  contractEnd?: string | null;
  status: "Available" | "Allocated" | "Suspended" | "Deactivated";
  costCentre: string;
};

const API = (process.env.NEXT_PUBLIC_API_BASE_URL || "http://localhost:5080").replace(/\/$/, "");

const statusNames = ["Available", "Allocated", "Suspended", "Deactivated"] as const;

function normalizeStatus(value: unknown): Sim["status"] {
  if (typeof value === "number") return statusNames[value] ?? "Available";
  if (typeof value === "string") {
    const match = statusNames.find(item => item.toLowerCase() === value.toLowerCase());
    if (match) return match;
  }
  return "Available";
}

function normalizeSim(value: Record<string, unknown>): Sim {
  return {
    ...value,
    id: Number(value.id ?? 0),
    operator: String(value.operator ?? ""),
    phoneNumber: String(value.phoneNumber ?? ""),
    iccid: String(value.iccid ?? ""),
    planType: String(value.planType ?? ""),
    monthlyCost: Number(value.monthlyCost ?? 0),
    status: normalizeStatus(value.status),
    costCentre: String(value.costCentre ?? "")
  } as Sim;
}
export default function Home() {
  const [sims, setSims] = useState<Sim[]>([]);
  const [mode, setMode] = useState<"loading" | "api" | "error">("loading");
  const [connection, setConnection] = useState("Connecting to API");
  const [query, setQuery] = useState("");
  const [status, setStatus] = useState("All statuses");
  const [notice, setNotice] = useState("");
  const [showForm, setShowForm] = useState(false);
  const [saving, setSaving] = useState(false);
  const [form, setForm] = useState({ operator: "Safaricom", phoneNumber: "", iccid: "", planType: "Corporate voice + data", monthlyCost: "1500", costCentre: "" });
  const [role, setRole] = useState("");
  const [editing, setEditing] = useState<Sim | null>(null);
  const [edit, setEdit] = useState({ operator: "", planType: "", monthlyCost: "", contractStart: "", contractEnd: "", costCentre: "" });
  const [nextStatus, setNextStatus] = useState("Suspended");
  const [statusReason, setStatusReason] = useState("");
  const isAdmin = role === "Administrator";

  useEffect(() => {
    const token = sessionStorage.getItem("simAccessToken");
    if (!token) return;
    fetch(API + "/api/auth/me", { headers: { Authorization: "Bearer " + token }, cache: "no-store" })
      .then(r => r.ok ? r.json() : null).then(me => setRole(me?.role ?? "")).catch(() => setRole(""));
  }, []);

  function openEditor(sim: Sim) {
    setEditing(sim);
    setEdit({
      operator: sim.operator, planType: sim.planType, monthlyCost: String(sim.monthlyCost),
      contractStart: sim.contractStart ?? "", contractEnd: sim.contractEnd ?? "", costCentre: sim.costCentre
    });
    setNextStatus(sim.status === "Suspended" ? "Available" : "Suspended");
    setStatusReason("");
    setNotice("");
  }

  async function send(path: string, method: string, body: unknown, success: string) {
    setSaving(true);
    try {
      const response = await fetch(API + path, {
        method, headers: { "Content-Type": "application/json", Authorization: "Bearer " + (sessionStorage.getItem("simAccessToken") || "") },
        body: JSON.stringify(body)
      });
      const result = await response.json().catch(() => ({}));
      if (!response.ok) throw new Error(result.message || (response.status === 403 ? "Only administrators can change SIM records." : "The change was not saved."));
      setNotice(success);
      setEditing(null);
      await loadSims();
    } catch (error) {
      setNotice(error instanceof Error ? error.message : "The change was not saved.");
    } finally {
      setSaving(false);
    }
  }

  function saveDetails(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!editing) return;
    void send("/api/sims/" + editing.id, "PUT", {
      operator: edit.operator, planType: edit.planType, monthlyCost: Number(edit.monthlyCost),
      contractStart: edit.contractStart || null, contractEnd: edit.contractEnd || null, costCentre: edit.costCentre
    }, "SIM details updated and recorded in the audit log.");
  }

  function changeStatus(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!editing) return;
    if (nextStatus === "Deactivated" && !window.confirm("Deactivation is permanent. The SIM record is kept but can never be reactivated. Continue?")) return;
    void send("/api/sims/" + editing.id + "/status", "POST", { status: nextStatus, reason: statusReason },
      "SIM status changed to " + nextStatus + ".");
  }

  const loadSims = useCallback(async () => {
    const token = typeof window !== "undefined" ? sessionStorage.getItem("simAccessToken") : null;
    if (!token) {
      if (typeof window !== "undefined") window.location.href = "/login";
      return;
    }
    try {
      const response = await fetch(API + "/api/sims", { cache: "no-store", headers: { Authorization: "Bearer " + token } });
      if (response.status === 401) {
        sessionStorage.removeItem("simAccessToken");
        window.location.href = "/login";
        return;
      }
      if (!response.ok) throw new Error("API returned " + response.status);
      const data = await response.json();
      if (!Array.isArray(data)) throw new Error("Unexpected API response");
      setSims(data.map((item: unknown) => normalizeSim(item as Record<string, unknown>)));
      setMode("api");
      setConnection("Connected to API");
    } catch {
      setMode("error");
      setConnection("API unavailable");
      setSims([]);
      setNotice("Could not load inventory from the database. Check the API connection, then refresh.");
    }
  }, []);

  useEffect(() => { void loadSims(); }, [loadSims]);

  const filtered = useMemo(() => sims.filter(sim => {
    const haystack = [sim.operator, sim.phoneNumber, sim.iccid, sim.planType, sim.costCentre].join(" ").toLowerCase();
    return haystack.includes(query.toLowerCase()) && (status === "All statuses" || sim.status === status);
  }), [sims, query, status]);

  const totalMonthly = sims.reduce((sum, sim) => sum + Number(sim.monthlyCost || 0), 0);
  const activeCount = sims.filter(sim => sim.status === "Allocated").length;
  const availableCount = sims.filter(sim => sim.status === "Available").length;

  async function registerSim(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    setNotice("");
    if (!form.phoneNumber.trim() || !form.iccid.trim() || !form.costCentre.trim()) {
      setNotice("Phone number, ICCID and cost centre are required.");
      return;
    }
    if (mode !== "api") {
      setNotice("The database connection is unavailable. Refresh the inventory before registering a SIM.");
      return;
    }
    const newSim = {
      operator: form.operator,
      phoneNumber: form.phoneNumber.trim(),
      iccid: form.iccid.trim(),
      planType: form.planType,
      monthlyCost: Number(form.monthlyCost),
      costCentre: form.costCentre.trim(),
      status: "Available" as const
    };
    if (mode === "api") {
      setSaving(true);
      try {
        const response = await fetch(API + "/api/sims", {
          method: "POST",
          headers: { "Content-Type": "application/json", Authorization: "Bearer " + (sessionStorage.getItem("simAccessToken") || "") },
          body: JSON.stringify(newSim)
        });
        if (response.status === 409) throw new Error("A SIM with that ICCID or phone number already exists.");
        if (!response.ok) {
          const body = await response.json().catch(() => ({}));
          throw new Error(body.message || "Registration failed. Check the API and database.");
        }
        await loadSims();
        setNotice("SIM registered in the database.");
      } catch (error) {
        setNotice(error instanceof Error ? error.message : "Could not register SIM.");
        setSaving(false);
        return;
      }
      setSaving(false);
    }
    setForm({ operator: "Safaricom", phoneNumber: "", iccid: "", planType: "Corporate voice + data", monthlyCost: "1500", costCentre: "" });
    setShowForm(false);
  }

  return (
    <main className="app-shell">
      <aside className="sidebar">
        <div className="brand-lockup"><span className="brand-mark">S</span><div><strong>SIM Inventory</strong><small>ASSET CONTROL</small></div></div>
        <div className="workspace-label">WORKSPACE</div>
        <nav aria-label="Main navigation">
          <Link href="#inventory" className="nav-item selected"><span className="nav-symbol">▦</span> Inventory <span className="nav-count">{sims.length}</span></Link>
          <Link href="#overview" className="nav-item"><span className="nav-symbol">◫</span> Overview</Link>
          <Link href="/employees" className="nav-item"><span className="nav-symbol">♙</span> Employees</Link>
          <Link href="/allocations" className="nav-item"><span className="nav-symbol">⇄</span> Allocations</Link>
          <Link href="/billing" className="nav-item"><span className="nav-symbol">₭</span> Billing</Link>
          <Link href="/admin" className="nav-item"><span className="nav-symbol">⚙</span> User administration</Link>
          <Link href="/audit" className="nav-item"><span className="nav-symbol">≡</span> Audit log</Link>
          <Link href="/intelligence" className="nav-item"><span className="nav-symbol">⌁</span> Asset intelligence</Link>
          <Link href="/reports" className="nav-item"><span className="nav-symbol">▤</span> Reports</Link>
        </nav>
        <div className="sidebar-bottom"><span className="status-led" /> Development environment <small>Version 0.1.0</small></div>
      </aside>

      <section className="main-panel">
        <header className="topbar">
          <div className="breadcrumbs">Workspace <span>/</span> <strong>Inventory</strong></div>
          <div className="topbar-right"><span className={mode === "api" ? "connection good" : "connection"}><i />{connection}</span><button className="avatar" aria-label="Sign out" title="Sign out" onClick={() => { sessionStorage.removeItem("simAccessToken"); window.location.href = "/login"; }}>↗</button></div>
        </header>
        <div className="content">
          <section className="page-heading" id="overview">
            <div><div className="eyebrow">ASSET MANAGEMENT / SIM REGISTER</div><h1>SIM inventory</h1><p>Track corporate SIM assets, review status and maintain clean inventory records.</p></div>
            {isAdmin && <button className="primary-button" disabled={mode !== "api"} onClick={() => { setShowForm(v => !v); setNotice(""); }}>{showForm ? "Close form" : <><span>＋</span> Register SIM</>}</button>}
          </section>

          {notice && <div className="notice" role="status"><span>{notice}</span><button onClick={() => setNotice("")} aria-label="Dismiss notification">×</button></div>}

          {showForm && <section className="form-panel">
            <div className="panel-heading"><div><h2>Register a SIM</h2><p>Enter the inventory details. New SIMs start as available.</p></div></div>
            <form onSubmit={registerSim} className="sim-form">
              <label>Network operator<select value={form.operator} onChange={e => setForm({...form, operator:e.target.value})}><option>Safaricom</option><option>Airtel</option><option>Telkom Kenya</option><option>Other</option></select></label>
              <label>Phone number<input value={form.phoneNumber} onChange={e => setForm({...form, phoneNumber:e.target.value})} placeholder="2547XXXXXXXX" required /></label>
              <label>ICCID<input value={form.iccid} onChange={e => setForm({...form, iccid:e.target.value})} placeholder="SIM serial number" required /></label>
              <label>Plan type<select value={form.planType} onChange={e => setForm({...form, planType:e.target.value})}><option>Corporate voice + data</option><option>Corporate voice</option><option>Data bundle</option><option>Field operations</option></select></label>
              <label>Monthly cost (KES)<input type="number" min="0" step="0.01" value={form.monthlyCost} onChange={e => setForm({...form, monthlyCost:e.target.value})} required /></label>
              <label>Cost centre<input value={form.costCentre} onChange={e => setForm({...form, costCentre:e.target.value})} placeholder="e.g. OPS-014" required /></label>
              <div className="form-actions"><button className="secondary-button" type="button" onClick={() => setShowForm(false)}>Cancel</button><button className="primary-button" type="submit" disabled={saving}>{saving ? "Saving…" : "Save SIM"}</button></div>
            </form>
            <BulkSimImport onImported={loadSims} />
          </section>}

          {editing && <section className="form-panel">
            <div className="panel-heading"><div><h2>Manage {editing.phoneNumber}</h2><p>Phone number and ICCID identify the SIM and cannot be edited. Every change is written to the audit log.</p></div><button className="text-button" onClick={() => setEditing(null)}>Close</button></div>
            <form onSubmit={saveDetails} className="sim-form">
              <label>Network operator<select value={edit.operator} onChange={e => setEdit({...edit, operator:e.target.value})}><option>Safaricom</option><option>Airtel</option><option>Telkom Kenya</option><option>Other</option></select></label>
              <label>Plan type<input value={edit.planType} onChange={e => setEdit({...edit, planType:e.target.value})} required /></label>
              <label>Contracted monthly cost (KES)<input type="number" min="0" step="0.01" value={edit.monthlyCost} onChange={e => setEdit({...edit, monthlyCost:e.target.value})} required /></label>
              <label>Contract start<input type="date" value={edit.contractStart} onChange={e => setEdit({...edit, contractStart:e.target.value})} /></label>
              <label>Contract end<input type="date" value={edit.contractEnd} onChange={e => setEdit({...edit, contractEnd:e.target.value})} /></label>
              <label>Cost centre<input value={edit.costCentre} onChange={e => setEdit({...edit, costCentre:e.target.value})} required /></label>
              <div className="form-actions"><button className="primary-button" type="submit" disabled={saving || editing.status === "Deactivated"}>{saving ? "Saving…" : "Save details"}</button></div>
            </form>
            <form onSubmit={changeStatus} className="sim-form">
              <label>Change status<select value={nextStatus} onChange={e => setNextStatus(e.target.value)}>
                <option value="Available">{editing.status === "Suspended" ? "Lift suspension" : "Available"}</option>
                <option value="Suspended">Suspended (lost, damaged, under review)</option>
                <option value="Deactivated">Deactivated (permanent)</option>
              </select></label>
              <label>Reason<input value={statusReason} onChange={e => setStatusReason(e.target.value)} placeholder="e.g. Reported lost by holder" minLength={3} required /></label>
              <div className="form-actions"><button className="secondary-button" type="submit" disabled={saving || editing.status === "Deactivated"}>Apply status</button></div>
            </form>
          </section>}

          <section className="metrics" aria-label="Inventory summary">
            <article className="metric-card"><div className="metric-label">TOTAL SIMS <span className="metric-icon">▦</span></div><div className="metric-value">{sims.length}</div><div className="metric-foot">Records in current view</div></article>
            <article className="metric-card"><div className="metric-label">ALLOCATED <span className="metric-icon red">↗</span></div><div className="metric-value">{activeCount}</div><div className="metric-foot">Currently assigned</div></article>
            <article className="metric-card"><div className="metric-label">AVAILABLE <span className="metric-icon">○</span></div><div className="metric-value">{availableCount}</div><div className="metric-foot">Ready for allocation</div></article>
            <article className="metric-card"><div className="metric-label">MONTHLY COST <span className="metric-icon">KES</span></div><div className="metric-value cost">{totalMonthly.toLocaleString("en-KE", { maximumFractionDigits: 0 })}</div><div className="metric-foot">Contracted, across listed SIMs · KES</div></article>
          </section>

          <section className="inventory-panel" id="inventory">
            <div className="panel-heading"><div><h2>SIM records</h2><p>Inventory details and current status</p></div><button className="text-button" onClick={() => void loadSims()}>↻ Refresh</button></div>
            <div className="table-toolbar"><div className="search-wrap"><span>⌕</span><input aria-label="Search inventory" placeholder="Search operator, number, ICCID or cost centre" value={query} onChange={e => setQuery(e.target.value)} /></div><select className="filter-select" aria-label="Filter by status" value={status} onChange={e => setStatus(e.target.value)}><option>All statuses</option><option>Available</option><option>Allocated</option><option>Suspended</option><option>Deactivated</option></select></div>
            <div className="table-scroll"><table><thead><tr><th>SIM / ICCID</th><th>OPERATOR</th><th>PLAN TYPE</th><th>COST CENTRE</th><th>MONTHLY COST</th><th>STATUS</th>{isAdmin && <th />}</tr></thead><tbody>
              {filtered.map(sim => <tr key={sim.id}><td><div className="sim-primary">{sim.phoneNumber}</div><div className="sim-secondary">ICCID {sim.iccid}</div></td><td><span className="operator-dot">{sim.operator.slice(0,1)}</span>{sim.operator}</td><td>{sim.planType}</td><td><span className="cost-centre">{sim.costCentre}</span></td><td className="money">{Number(sim.monthlyCost).toLocaleString("en-KE", {style:"currency",currency:"KES",maximumFractionDigits:0})}</td><td><span className={"status-pill " + sim.status.toLowerCase()}><i />{sim.status}</span></td>{isAdmin && <td><button className="text-button" onClick={() => openEditor(sim)} disabled={sim.status === "Deactivated"}>Manage</button></td>}</tr>)}
              {filtered.length === 0 && <tr><td colSpan={isAdmin ? 7 : 6} className="empty-state">No SIM records match these filters.</td></tr>}
            </tbody></table></div>
            <footer className="table-footer"><span>Showing <strong>{filtered.length}</strong> of <strong>{sims.length}</strong> records</span><span>{mode === "api" ? "Live database data" : mode === "loading" ? "Connecting to database" : "Database unavailable"}</span></footer>
          </section>
          <footer className="page-footer"><span>SIM Inventory Management System</span><span>Development build · 2026</span></footer>
        </div>
      </section>
    </main>
  );
}
