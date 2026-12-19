import { Component, OnInit } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { HttpClient, HttpParams } from '@angular/common/http';
import { AuthService } from './auth.service';
import { FilterBarComponent, FilterOption } from './filter-bar.component';


interface AuditEntry {
  id: number;
  timestampUtc: string;
  category: string;
  action: string;
  actorUserId: string | null;
  actorName: string | null;
  targetId: string | null;
  details: string | null;
  correlationId: string | null;
  ipAddress: string | null;
}

/**
 * Audit trail search. Unlike the Logs page this is not a live stream: it queries the
 * persisted AuditEntries table, so it supports date ranges and paging. Timestamps are stored
 * in UTC and rendered in the browser's local zone - an auditor scanning for "what happened
 * at 3pm" needs local times, while the underlying filter stays UTC-correct.
 */
@Component({
  selector: 'app-audit',
  standalone: true,
  imports: [FormsModule, FilterBarComponent],
  template: `
    <h2>Audit trail</h2>
    <section class="card stack">
      <app-filter-bar
        [options]="categoryOptions()"
        allLabel="All entities"
        searchPlaceholder="Action, detail or correlation id"
        applyLabel="Search"
        selectName="auditCategory"
        searchName="auditQuery"
        [(selected)]="category"
        [(search)]="query"
        [error]="error"
        [busy]="loading"
        (apply)="search()"
        (resetted)="reset()">
        <div extra>
          <!-- Named windows come from the server (AuditRanges), so "last 24 hours" means the
               same span here, in the API and in what Hermes reports. Choosing a preset clears
               the explicit dates because the API gives explicit dates precedence, and leaving
               stale dates visible next to an applied preset would be misleading. -->
          <select [(ngModel)]="range" name="auditRange" (ngModelChange)="pickRange()">
            <option value="">Custom dates</option>
            @for (r of ranges; track r.value) { <option [value]="r.value">{{r.label}}</option> }
          </select>
          <label>From <input type="date" [(ngModel)]="from" name="from" [disabled]="!!range"></label>
          <label>To <input type="date" [(ngModel)]="to" name="to" [disabled]="!!range"></label>
          <input placeholder="User" [(ngModel)]="actor" name="actor">
        </div>
      </app-filter-bar>

      @if (loading) { <p class="hint">Searching...</p> }

      @if (entries.length) {
        <table class="audit-table">
          <thead>
            <tr><th>When</th><th>Entity</th><th>Action</th><th>Who</th><th>Target</th><th>Details</th></tr>
          </thead>
          <tbody>
            @for (e of entries; track e.id) {
              <tr>
                <td>{{local(e.timestampUtc)}}</td>
                <td>{{e.category}}</td>
                <td>{{e.action}}</td>
                <td>{{e.actorName || e.actorUserId || 'anonymous'}}</td>
                <td><code>{{short(e.targetId)}}</code></td>
                <td>
                  {{e.details}}
                  @if (e.correlationId) { <div class="hint">corr {{e.correlationId}}</div> }
                </td>
              </tr>
            }
          </tbody>
        </table>
      } @else if (!loading) {
        <p class="hint">No matching entries.</p>
      }

      <p class="hint">
        {{entries.length}} entries
        @if (truncated) { &middot; showing the newest {{take}}, narrow the range to see more }
      </p>
    </section>
  `
})
export class AuditComponent implements OnInit {
  entries: AuditEntry[] = [];
  categories: string[] = [];

  // Mirrors AuditRanges.Names on the server. Kept here only for the labels; the actual window
  // is resolved server-side, so this list can never invent a range the API would reject.
  readonly ranges: FilterOption[] = [
    { value: 'last24h', label: 'Last 24 hours' },
    { value: 'today', label: 'Today' },
    { value: 'week', label: 'Last 7 days' },
    { value: 'month', label: 'Last 30 days' },
    { value: '2months', label: 'Last 2 months' },
    { value: 'year', label: 'Last year' },
    { value: 'all', label: 'All time' }
  ];

  range = '';
  from = '';
  to = '';
  category = '';
  actor = '';
  query = '';
  take = 200;
  truncated = false;
  loading = false;
  error = '';

  constructor(private http: HttpClient, private auth: AuthService) {}

  categoryOptions(): FilterOption[] { return this.categories.map(c => ({ value: c, label: c })); }

  ngOnInit() {
    // Categories come from the server so the dropdown can never list an entity type that no
    // longer exists, or miss one that was added in code.
    this.http.get<string[]>('/api/audit/categories').subscribe({
      next: c => this.categories = c,
      error: () => { /* leave the dropdown empty; the text search still works */ }
    });
    this.search();
  }

  /** Picking a preset clears the explicit dates so what is shown matches what is applied. */
  pickRange() {
    if (this.range) { this.from = ''; this.to = ''; }
    this.search();
  }

  search() {
    this.loading = true;
    this.error = '';
    let params = new HttpParams().set('take', this.take);
    // Only one window can be in force. The API ignores 'range' when dates are present, so
    // sending both would make the result disagree with the dropdown selection.
    if (this.range) params = params.set('range', this.range);
    else {
      if (this.from) params = params.set('from', this.from);
      if (this.to) params = params.set('to', this.to);
    }
    if (this.category) params = params.set('category', this.category);
    if (this.actor.trim()) params = params.set('actor', this.actor.trim());
    if (this.query.trim()) params = params.set('q', this.query.trim());

    this.http.get<{ count: number; truncated: boolean; entries: AuditEntry[] }>(
      '/api/audit', { params }).subscribe({
      next: r => {
        this.entries = r.entries;
        this.truncated = r.truncated;
        this.loading = false;
      },
      error: e => {
        this.loading = false;
        this.error = e?.error?.error || `Audit search failed (HTTP ${e.status})`;
      }
    });
  }

  reset() {
    this.range = this.from = this.to = this.category = this.actor = this.query = '';
    this.search();
  }

  local(iso: string) { return new Date(iso).toLocaleString(); }

  // Ids are long GUIDs; the first 8 characters identify a row on screen and the full value
  // is still retrievable from the API if needed.
  short(value: string | null) { return value && value.length > 12 ? value.slice(0, 8) + '…' : (value || ''); }
}
