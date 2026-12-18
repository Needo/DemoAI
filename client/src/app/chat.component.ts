import { Component } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { HttpClient } from '@angular/common/http';

interface Msg { me: boolean; text: string; }

@Component({
  selector: 'app-chat',
  standalone: true,
  imports: [FormsModule],
  template: `
    <h2>Chat</h2>
    <div class="chat-log">
      @for (m of messages; track $index) {
        <div class="msg" [class.me]="m.me">{{ m.text }}</div>
      } @empty {
        <div class="empty">Start the conversation…</div>
      }
    </div>
    <div class="composer">
      <input placeholder="Type a message" [(ngModel)]="input" name="msg"
             (keyup.enter)="send()" [disabled]="busy">
      <button class="primary" (click)="send()" [disabled]="busy">Send</button>
    </div>
  `
})
export class ChatComponent {
  messages: Msg[] = [];
  input = '';
  busy = false;

  constructor(private http: HttpClient) {}

  send() {
    const text = this.input.trim();
    if (!text || this.busy) return;
    this.messages.push({ me: true, text });
    this.input = '';
    this.busy = true;
    this.http.post<{ reply: string }>('/api/chat', { message: text }).subscribe({
      next: r => { this.messages.push({ me: false, text: r.reply }); this.busy = false; },
      error: () => { this.messages.push({ me: false, text: '(Hermes request failed)' }); this.busy = false; }
    });
  }
}
