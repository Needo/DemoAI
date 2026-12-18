import { Component, OnInit } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { HttpClient } from '@angular/common/http';

@Component({
  selector: 'app-settings',
  standalone: true,
  imports: [FormsModule],
  template: `
    <h2>Hermes Settings</h2>
    <div class="card stack">
      <label>Endpoint</label>
      <input placeholder="http://host:8642/v1" [(ngModel)]="endpoint" name="endpoint">
      <label>API key</label>
      <input type="password" [placeholder]="hasKey ? '(saved - leave blank to keep)' : 'API key'"
             [(ngModel)]="apiKey" name="apikey">
      <div><button class="primary" (click)="save()">Save</button>
      @if (saved) { <span class="ok">Saved</span> }</div>
      @if (error) { <div class="error">{{ error }}</div> }
    </div>
  `
})
export class SettingsComponent implements OnInit {
  endpoint = '';
  apiKey = '';
  hasKey = false;
  saved = false;
  error = '';

  constructor(private http: HttpClient) {}

  ngOnInit() {
    this.http.get<{ endpoint: string; hasKey: boolean }>('/api/settings/hermes').subscribe({
      next: s => { this.endpoint = s.endpoint; this.hasKey = s.hasKey; },
      error: () => this.error = 'Could not load settings'
    });
  }

  save() {
    this.saved = false;
    this.error = '';
    this.http.put('/api/settings/hermes', { endpoint: this.endpoint, apiKey: this.apiKey }).subscribe({
      next: () => { this.saved = true; this.hasKey = this.hasKey || !!this.apiKey; this.apiKey = ''; },
      error: () => this.error = 'Save failed'
    });
  }
}
