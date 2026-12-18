import { Component } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { HttpClient } from '@angular/common/http';
import { AuthService } from './auth.service';

interface Msg { me: boolean; text: string; stage?: string; }

@Component({
  selector: 'app-chat',
  standalone: true,
  imports: [FormsModule],
  template: `
    <h2>Chat</h2>
    <div class="chat-log">
      @for (m of messages; track $index) {
        <div class="msg" [class.me]="m.me">@if (m.stage) { <small>{{m.stage}}</small><br> }{{ m.text }}</div>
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

  constructor(private http: HttpClient, private auth: AuthService) {}

  send() {
    const text = this.input.trim();
    if (!text || this.busy) return;
    this.messages.push({ me: true, text });
    this.input = '';
    this.busy = true;
    const reply: Msg = { me: false, text: '', stage: 'Thinking…' }; this.messages.push(reply);
    fetch('/api/chat/stream', { method: 'POST', headers: { 'Content-Type': 'application/json', Authorization: `Bearer ${this.auth.token}` }, body: JSON.stringify({ message: text }) })
      .then(async response => {
        if (!response.ok || !response.body) throw new Error('Hermes request failed');
        const reader = response.body.getReader(), decoder = new TextDecoder(); let buffer = '';
        while (true) {
          const { value, done } = await reader.read(); if (done) break;
          buffer += decoder.decode(value, { stream: true }); const events = buffer.split('\n\n'); buffer = events.pop() ?? '';
          for (const event of events) {
            const type = event.match(/^event: (.+)$/m)?.[1], data = event.match(/^data: (.+)$/m)?.[1];
            if (type === 'stage' && data === 'thinking') reply.stage = 'Thinking…';
            if (type === 'stage' && data === 'complete') reply.stage = 'Done';
            if (type === 'delta' && data) { reply.stage = 'Responding'; reply.text += JSON.parse(data); }
          }
        }
        this.busy = false;
      }).catch(() => { reply.stage = 'Error'; reply.text = 'Hermes request failed'; this.busy = false; });
  }
}
