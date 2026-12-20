import { Component, ElementRef, OnInit, ViewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { HttpClient } from '@angular/common/http';
import { DatePipe } from '@angular/common';
import { AuthService } from './auth.service';
import { Router } from '@angular/router';

interface Msg { me: boolean; text: string; stage?: string; loginRequired?: boolean; }
interface Session { id: string; title: string; createdUtc: string; updatedUtc: string; }

@Component({
  selector: 'app-chat',
  standalone: true,
  imports: [FormsModule, DatePipe],
  template: `
    <h2>Chat</h2>
    <div class="chat-wrap">
      <aside class="chat-panel">
        <button class="primary" (click)="newChat()">+ New chat</button>
        <div class="chat-sessions">
          @for (s of sessions; track s.id) {
            <div class="session" [class.active]="s.id === sessionId" (click)="openSession(s.id)">
              <div class="session-title">{{ s.title }}</div>
              <div class="session-meta">{{ s.updatedUtc | date:'MMM d, HH:mm' }}</div>
              <button class="session-del" title="Delete chat" (click)="removeSession(s.id, $event)">&times;</button>
            </div>
          } @empty {
            <div class="session-empty">No chats yet.</div>
          }
        </div>
      </aside>
      <div class="chat-main">
        <div class="chat-log">
          @for (m of messages; track $index) {
            <div class="msg" [class.me]="m.me">@if (m.stage) { <small>{{m.stage}}</small><br> }{{ m.text }}@if (m.loginRequired) { <br><button class="sm" (click)="goToLogin()">Sign in</button> }</div>
          } @empty {
            <div class="empty">Start the conversation&hellip;</div>
          }
        </div>
        <div class="composer">
          <!-- No [disabled] here on purpose: disabling the input mid-reply is what used to
               steal focus after sending. send() ignores re-entry while busy, so the user can
               keep typing the next message straight away. -->
          <input #msgInput placeholder="Type a message" [(ngModel)]="input" name="msg"
                 (keyup.enter)="send()">
          <button class="primary" (click)="send()" [disabled]="busy">Send</button>
        </div>
      </div>
    </div>
  `
})
export class ChatComponent implements OnInit {
  messages: Msg[] = [];
  input = '';
  busy = false;
  sessions: Session[] = [];
  sessionId: string | null = null;

  @ViewChild('msgInput') inputRef?: ElementRef<HTMLInputElement>;

  constructor(private http: HttpClient, private auth: AuthService, private router: Router) {}

  ngOnInit(): void { this.loadSessions(); }

  loadSessions(): void {
    // Silently ignored on failure (e.g. expired session): the interceptor handles the
    // redirect, and an empty panel is the honest state either way.
    this.http.get<Session[]>('/api/chat/sessions').subscribe({ next: s => this.sessions = s, error: () => {} });
  }

  newChat(): void {
    if (this.busy) return;
    this.sessionId = null;
    this.messages = [];
    this.input = '';
    this.focusInput();
  }

  openSession(id: string): void {
    if (this.busy || id === this.sessionId) return;
    this.http.get<{ session: Session; messages: { role: string; content: string }[] }>(
      `/api/chat/sessions/${id}/messages`)
      .subscribe({
        next: res => {
          this.sessionId = id;
          this.messages = res.messages.map(m => ({ me: m.role === 'user', text: m.content }));
          this.focusInput();
        },
        error: () => { this.loadSessions(); } // stale list entry (deleted elsewhere): refresh it
      });
  }

  removeSession(id: string, event: MouseEvent): void {
    event.stopPropagation(); // not a "select this session" click
    if (!confirm('Delete this chat and its history?')) return;
    this.http.delete(`/api/chat/sessions/${id}`).subscribe({
      next: () => {
        this.sessions = this.sessions.filter(s => s.id !== id);
        if (this.sessionId === id) this.newChat();
      },
      error: () => this.loadSessions()
    });
  }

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
    fetch('/api/chat/stream', { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Correlation-Id': correlationId, Authorization: `Bearer ${this.auth.token}` }, body: JSON.stringify({ message: text, sessionId: this.sessionId }) })
      .then(async response => {
        if (response.status === 401) {
          // Chat streams through fetch, so the interceptor cannot see this response;
          // mark expiry here for the same reason the interceptor does.
          this.auth.markExpired(); reply.stage = 'Session expired'; reply.text = 'Your session has expired. Redirecting to sign in…'; this.busy = false;
          setTimeout(() => this.router.navigate(['/login']), 1200); return;
        }
        if (response.status === 404) {
          // The session was deleted (here or in another tab) between loading and sending.
          reply.stage = 'Error'; reply.text = 'That chat no longer exists. Start a new message to continue.';
          this.sessionId = null; this.busy = false; this.loadSessions(); this.focusInput(); return;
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
            if (type === 'session' && data) this.sessionId = JSON.parse(data); // new chats learn their id here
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
        this.loadSessions(); // pick up the new/updated session and its sort position
        this.focusInput();
      }).catch(() => { reply.stage = 'Error'; reply.text = 'Could not connect to the chat service. Check your connection and try again.'; this.busy = false; this.focusInput(); });
  }

  // Focus back into the composer once a turn finishes, so the keyboard never has to leave
  // it; setTimeout(0) makes this run after Angular's next change detection.
  private focusInput(): void { setTimeout(() => this.inputRef?.nativeElement.focus(), 0); }

  goToLogin() { this.router.navigate(['/login']); }
}
