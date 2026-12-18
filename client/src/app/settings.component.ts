import { Component } from '@angular/core';
import { FormsModule } from '@angular/forms';

@Component({
  selector: 'app-settings',
  standalone: true,
  imports: [FormsModule],
  template: `
    <h2>Hermes Settings</h2>
    <div class="card stack">
      <label>Endpoint</label>
      <input placeholder="https://..." [(ngModel)]="endpoint" name="endpoint">
      <label>API key</label>
      <input type="password" placeholder="API key" [(ngModel)]="apiKey" name="apikey">
      <div><button class="primary" (click)="save()">Save</button>
      @if (saved) { <span class="ok">Saved</span> }</div>
    </div>
  `
})
export class SettingsComponent {
  endpoint = localStorage.getItem('hermes.endpoint') ?? '';
  apiKey = localStorage.getItem('hermes.apiKey') ?? '';
  saved = false;

  save() {
    localStorage.setItem('hermes.endpoint', this.endpoint);
    localStorage.setItem('hermes.apiKey', this.apiKey);
    this.saved = true;
  }
}
