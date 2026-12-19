import { Component, OnDestroy, OnInit } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { HttpClient } from '@angular/common/http';
import { AuthService } from './auth.service';

interface LogLine { line: string; level: string | null; time: string | null; }

@Component({
  selector: 'app-logs',
  standalone: true,
  imports: [FormsModule],
  template: `
    <h2>Live logs</h2>
    <section class="card stack">
      <div class="row">
        <select [value]="selected" (change)="select($any($event.target).value)">
          <option value="">Latest (today)</option>
          @for (file of files; track file) { <option [value]="file">{{file}}</option> }
        </select>

        <select [(ngModel)]="level" name="level" (ngModelChange)="reconnect()">
          <option value="">All levels</option>
          <option value="debug">Debug+</option>
          <option value="info">Info+</option>
          <option value="warn">Warnings+</option>
          <option value="error">Errors only</option>
        </select>

        <input placeholder="Filter text or correlation id" [(ngModel)]="query" name="query"
               (keyup.enter)="reconnect()">
        <button (click)="reconnect()">Apply</button>
        <button (click)="clear()">Clear</button>
        <button (click)="copy()">{{copied ? 'Copied' : 'Copy'}}</button>
      </div>

      @if (!streaming) { <p class="hint">Open this page, then use the app — new log lines appear live.</p> }
      <div class="log-view"><pre>{{text()}}</pre></div>
      @if (error) { <p class="error">{{error}}</p> }
    </section>
  `
})
export class LogsComponent implements OnInit, OnDestroy {
  files: string[] = [];
  selected = '';
  level = '';
  query = '';
  lines: LogLine[] = [];
  error = '';
  copied = false;
  streaming = false;
  private abort?: AbortController;

  constructor(private http: HttpClient, private auth: AuthService) {}

  ngOnInit() {
    this.http.get<{ name: string }[]>('/api/logs').subscribe({
      next: f => this.files = f.map(x => x.name),
      error: () => this.error = 'Could not list log files'
    });
    this.connect();
  }

  ngOnDestroy() { this.stop(); }
  select(name: string) { this.selected = name; this.reconnect(); }
  clear() { this.lines = []; }
  // Angular templates do not allow arrow functions in bindings, so the join lives here.
  text() { return this.lines.map(l => l.line).join('\n'); }
  reconnect() { this.lines = []; this.connect(); }

  private stop() { this.abort?.abort(); this.abort = undefined; this.streaming = false; }

  private async connect() {
    this.stop();
    this.error = '';
    const controller = new AbortController();
    this.abort = controller;
    this.streaming = true;

    const params = new URLSearchParams();
    if (this.selected) params.set('file', this.selected);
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
          try { this.lines.push(JSON.parse(data)); } catch { /* partial frame, skip */ }
        }
        if (this.lines.length > 3000) this.lines.splice(0, 500);
        setTimeout(() => document.querySelector('.log-view')?.scrollTo(0, 1e9));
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
