"use client";

import { useState } from "react";

const API = (process.env.NEXT_PUBLIC_API_BASE_URL || "http://localhost:5080").replace(/\/$/, "");

// Bulk registration from an operator delivery list. The API validates the whole file first and
// registers nothing if any row is wrong, so a batch is never half-registered.
export default function BulkSimImport({ onImported }: { onImported: () => void | Promise<void> }) {
  const [busy, setBusy] = useState(false);
  const [notice, setNotice] = useState("");
  const [errors, setErrors] = useState<string[]>([]);

  async function upload(file: File | undefined) {
    if (!file) return;
    setBusy(true); setNotice(""); setErrors([]);
    try {
      const token = sessionStorage.getItem("simAccessToken");
      if (!token) { window.location.href = "/login"; return; }
      const response = await fetch(API + "/api/admin/sims/import", {
        method: "POST", cache: "no-store", body: await file.text(),
        headers: { Authorization: "Bearer " + token, "Content-Type": "text/csv" }
      });
      const body = await response.json().catch(() => ({}));
      if (!response.ok) { setErrors(body.errors ?? []); throw new Error(body.message || "The SIM list was not imported."); }
      setNotice(`${body.registered} SIMs registered as available. Each one is recorded in the audit log.`);
      await onImported();
    } catch (e) { setNotice(e instanceof Error ? e.message : "The SIM list was not imported."); }
    finally { setBusy(false); }
  }

  return <div className="bulk-import">
    <h3>Register many SIMs at once</h3>
    <p>Upload the operator&apos;s delivery list as CSV with columns <code>phone_number</code>, <code>iccid</code>, <code>operator</code>, <code>plan_type</code>, <code>monthly_cost</code>, <code>cost_centre</code> and optionally <code>contract_start</code> and <code>contract_end</code> (YYYY-MM-DD). If any row is wrong or already registered, nothing is imported.</p>
    <label>SIM list (.csv)<input type="file" accept=".csv,text/csv" disabled={busy} onChange={e => { void upload(e.target.files?.[0]); e.target.value = ""; }} /></label>
    {busy && <p role="status">Importing…</p>}
    {notice && <p className="admin-notice" role="status">{notice}</p>}
    {errors.length > 0 && <ul className="auth-error">{errors.map(e => <li key={e}>{e}</li>)}</ul>}
  </div>;
}
