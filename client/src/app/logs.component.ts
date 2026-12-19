import { Component, OnDestroy, OnInit } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { HttpClient } from '@angular/common/http';
import { AuthService } from './auth.service';
import { FilterBarComponent, FilterOption } from './filter-bar.component';

interface LogLine { line: string; level: string | null; time: string | null; }

@Component({
  selector: 'app-logs',
  standalone: true,
  imports: [FormsModule, FilterBarComponent],
  template: `
    <h2>Live logs</h2>
    <section class="card stack">
      <app-filter-bar
        [options]="levels"
        allLabel="All levels"
        searchPlaceholder="Filter text or correlation id"
        applyLabel="Apply"
        selectName="logLevel"
        searchName="logQuery"
        [(selected)]="level"
        [(search)]="query"
        [error]="error"
        (apply)="reconnect()"
        (resetted)="reconnect()">
        <select extra [value]="selectedFile" (change)="pickFile($any($event.target).value)">
          <option value="">Latest (today)</option>
          @for (file of files; track file) { <option [value]="file">{{file}}</option> }
        </select>
        <div actions>
          <button (click)="clear()">Clear</button>
          <button (click)="copy()">{{copied ? 'Copied' : 'Copy'}}</button>
        </div>
      </app-filter-bar>

      <!-- Newest first, so new lines never scroll out of view and a pinned "Follow"
           button is unnecessary: the thing you are watching stays at the top. -->
      <div class="log-view"><pre>{{text()}}</pre></div>
      <p class="hint">{{ lines.length }} lines @if (!streaming) { &middot; {{ error || 'not connected' }} }</p>
    </section>
  `
})
export class LogsComponent implements OnInit, OnDestroy {
  files: string[] = [];
  selectedFile = '';

  // Same tokens the API's ParseLevel accepts (Serilog short forms), so a choice here can
  // never produce a filter the server silently ignores.
  readonly levels: FilterOption[] = [
    { value: 'debug', label: 'Debug+' },
    { value: 'info', label: 'Info+' },
    { value: 'warn', label: 'Warnings+' },
    { value: 'error', label: 'Errors only' }
  ];

  level = '';
  query = '';
  lines: LogLine[] = [];
  error = '';
  copied = false;
  streaming = false;
  private abort?: AbortController;

  constructor(private http: HttpClient, private auth: AuthService) {}

  ngOnInit() { this.reloadFiles(); this.connect(); }
  ngOnDestroy() { this.stop(); }

  reloadFiles() {
    this.http.get<{ name: string }[]>('/api/logs').subscribe({
      next: f => this.files = f.map(x => x.name),
      error: () => this.error = 'Could not list log files'
    });
  }

  pickFile(name: string) { this.selectedFile = name; this.reconnect(); }
  clear() { this.lines = []; }
  reconnect() { this.lines = []; this.error = ''; this.reloadFiles(); this.connect(); }

  // Newest first: each incoming line goes to the front of the list.
  text() { return this.lines.map(l => l.line).join('\n'); }

  private stop() { this.abort?.abort(); this.abort = undefined; this.streaming = false; }

  private async connect() {
    this.stop();
    this.error = '';
    const controller = new AbortController();
    this.abort = controller;
    this.streaming = true;

    const params = new URLSearchParams();
    if (this.selectedFile) params.set('file', this.selectedFile);
    if (this.level) params.set('level', this.level);
    if (this.query.trim()) params.set('q', this.query.trim());

    try {
      const response = await fetch(`/api/logs/stream?${params}`, {
        headers: { Authorization: `Bearer ${this.auth.token}` },
        signal: controller.signal
      });
      if (response.status === 404) { this.error = 'No log file exists yet. Use the app, then reload.'; this.streaming = false; return; }
      if (!response.ok || !response.body) throw new Error(`Unable to read logs (${response.status})`);

      const reader = response.body.getReader(), decoder = new TextDecoder();
      let buffer = '';
      while (true) {
        const { value, done } = await reader.read(); if (done) break;
        buffer += decoder.decode(value, { stream: true });
        const events = buffer.split('\n\n'); buffer = events.pop() ?? '';
        for (const event of events) {
          const data = event.split('\n').find(l => l.startsWith('data: '))?.slice(6);
          if (!data) continue;
          try { this.lines.unshift(JSON.parse(data)); } catch { /* partial frame, skip */ }
        }
        // Keep the newest window; older lines are still available in the file itself.
        if (this.lines.length > 3000) this.lines.length = 3000;
      }
      this.streaming = false;
    } catch (e) {
      this.streaming = false;
      if (!controller.signal.aborted)
        this.error = e instanceof Error ? e.message : 'Log stream disconnected';
    }
  }

  async copy() {
    await navigator.clipboard.writeText(this.text());
    this.copied = true;
    setTimeout(() => this.copied = false, 1500);
  }
}
