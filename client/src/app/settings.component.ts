import { Component } from '@angular/core';
import { FormsModule } from '@angular/forms';

@Component({
  selector: 'app-settings',
  standalone: true,
  imports: [FormsModule],
  template: `
    <h2>Hermes Settings</h2>
    <div><input placeholder="Endpoint" size="45" [(ngModel)]="endpoint" name="endpoint"></div>
    <div><input type="password" placeholder="API key" size="45" [(ngModel)]="apiKey" name="apikey"></div>
    <button (click)="save()">Save</button>
    @if (saved) { <span class="ok">Saved</span> }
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
