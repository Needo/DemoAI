import { Component } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { HttpClient } from '@angular/common/http';
import { AuthService } from './auth.service';
import { Router } from '@angular/router';

interface Msg { me: boolean; text: string; stage?: string; loginRequired?: boolean; }

@Component({
  selector: 'app-chat',
  standalone: true,
  imports: [FormsModule],
  template: `
    <h2>Chat</h2>
    <div class="chat-log">
      @for (m of messages; track $index) {
        <div class="msg" [class.me]="m.me">@if (m.stage) { <small>{{m.stage}}</small><br> }{{ m.text }}@if (m.loginRequired) { <br><button class="sm" (click)="goToLogin()">Sign in</button> }</div>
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

  constructor(private http: HttpClient, private auth: AuthService, private router: Router) {}

  send() {
    const text = this.input.trim();
    if (!text || this.busy) return;
    this.messages.push({ me: true, text });
    this.input = '';
    this.busy = true;
    const reply: Msg = { me: false, text: '', stage: 'Thinking…' }; this.messages.push(reply);
    // Correlation id lets the user paste this request's id into the Logs page filter.
    const correlationId = crypto.randomUUID ? crypto.randomUUID().replace(/-/g, '').slice(0, 12)
                                            : Math.random().toString(36).slice(2, 14);
    fetch('/api/chat/stream', { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Correlation-Id': correlationId, Authorization: `Bearer ${this.auth.token}` }, body: JSON.stringify({ message: text }) })
      .then(async response => {
        if (response.status === 401) {
          // Chat streams through fetch, so the interceptor cannot see this response;
          // mark expiry here for the same reason the interceptor does.
          this.auth.markExpired(); reply.stage = 'Session expired'; reply.text = 'Your session has expired. Redirecting to sign in…'; this.busy = false;
          setTimeout(() => this.router.navigate(['/login']), 1200); return;
        }
        if (!response.ok || !response.body) throw new Error(`Chat request failed (${response.status}).`);
        const reader = response.body.getReader(), decoder = new TextDecoder(); let buffer = '';
        while (true) {
          const { value, done } = await reader.read(); if (done) break;
          buffer += decoder.decode(value, { stream: true }); const events = buffer.split('\n\n'); buffer = events.pop() ?? '';
          for (const event of events) {
            const type = event.match(/^event: (.+)$/m)?.[1], data = event.match(/^data: (.+)$/m)?.[1];
            if (type === 'stage' && data === 'thinking') reply.stage = 'Thinking…';
            if (type === 'stage' && data === 'complete') reply.stage = 'Done';
            if (type === 'delta' && data) { reply.stage = 'Responding'; reply.text += JSON.parse(data); }
            // The API reports Hermes failures inside the stream, since headers are already sent.
            if (type === 'error' && data) {
              reply.stage = 'Error';
              const detail = JSON.parse(data) as string;
              reply.text = reply.text || `The AI service failed: ${detail}\n(Correlation id ${correlationId} — paste it into the Logs page filter.)`;
            }
          }
        }
        this.busy = false;
      }).catch(() => { reply.stage = 'Error'; reply.text = 'Could not connect to the chat service. Check your connection and try again.'; this.busy = false; });
  }

  goToLogin() { this.router.navigate(['/login']); }
}
