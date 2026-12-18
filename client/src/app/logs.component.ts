import { Component, OnDestroy, OnInit } from '@angular/core';
import { AuthService } from './auth.service';

@Component({ selector: 'app-logs', standalone: true, template: `
  <h2>Live logs</h2>
  <section class="card stack">
    <div class="row">
      <select [value]="selected" (change)="select($any($event.target).value)">
        @for (file of files; track file) { <option [value]="file">{{file}}</option> }
      </select>
      <button (click)="copy()">{{copied ? 'Copied' : 'Copy logs'}}</button>
    </div>
    <div class="log-view" #view><pre>{{lines.join('\n')}}</pre></div>
    @if (error) { <p class="error">{{error}}</p> }
  </section>
` })
export class LogsComponent implements OnInit, OnDestroy {
  files = ['diag-req.txt', 'diag-auth.txt', 'diag-jwt.txt']; selected = this.files[0]; lines: string[] = [];
  error = ''; copied = false; private abort?: AbortController;
  constructor(private auth: AuthService) {}
  ngOnInit() { this.connect(); }
  ngOnDestroy() { this.abort?.abort(); }
  select(name: string) { this.selected = name; this.lines = []; this.connect(); }
  private async connect() {
    this.abort?.abort(); this.abort = new AbortController(); this.error = '';
    try {
      const response = await fetch(`/api/logs/${encodeURIComponent(this.selected)}/stream`, { headers: { Authorization: `Bearer ${this.auth.token}` }, signal: this.abort.signal });
      if (!response.ok || !response.body) throw new Error(`Unable to read log (${response.status})`);
      const reader = response.body.getReader(), decoder = new TextDecoder(); let buffer = '';
      while (true) {
        const { value, done } = await reader.read(); if (done) break;
        buffer += decoder.decode(value, { stream: true }); const events = buffer.split('\n\n'); buffer = events.pop() ?? '';
        for (const event of events) { const data = event.split('\n').find(line => line.startsWith('data: '))?.slice(6); if (data) { this.lines.push(JSON.parse(data)); if (this.lines.length > 3000) this.lines.splice(0, 500); setTimeout(() => document.querySelector('.log-view')?.scrollTo(0, 1e9)); } }
      }
    } catch (e) { if (!this.abort.signal.aborted) this.error = e instanceof Error ? e.message : 'Log stream disconnected'; }
  }
  async copy() { await navigator.clipboard.writeText(this.lines.join('\n')); this.copied = true; setTimeout(() => this.copied = false, 1500); }
}
