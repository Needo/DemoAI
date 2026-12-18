import { Component, OnInit } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { HttpClient } from '@angular/common/http';

interface User { id: string; userName: string; email: string; }

@Component({
  selector: 'app-users',
  standalone: true,
  imports: [FormsModule],
  template: `
    <h2>Users</h2>
    <div class="card row">
      <input placeholder="Username" [(ngModel)]="nu.username" name="nu">
      <input placeholder="Email" [(ngModel)]="nu.email" name="ne">
      <input type="password" placeholder="Password" [(ngModel)]="nu.password" name="np">
      <button class="primary" (click)="create()">Add user</button>
    </div>
    @if (error) { <div class="error">{{ error }}</div> }
    <div class="card table-wrap">
    <table>
      <thead><tr><th>Username</th><th>Email</th><th></th></tr></thead>
      <tbody>
      @for (u of users; track u.id) {
        <tr>
          @if (editing?.id === u.id) {
            <td><input [(ngModel)]="editing!.userName" name="eu"></td>
            <td><input [(ngModel)]="editing!.email" name="ee"></td>
            <td class="actions"><button class="sm primary" (click)="save()">Save</button><button class="sm" (click)="editing = null">Cancel</button></td>
          } @else {
            <td>{{ u.userName }}</td>
            <td>{{ u.email }}</td>
            <td class="actions"><button class="sm" (click)="edit(u)">Edit</button><button class="sm danger" (click)="remove(u)">Delete</button></td>
          }
        </tr>
      }
      </tbody>
    </table>
    </div>
  `
})
export class UsersComponent implements OnInit {
  users: User[] = [];
  nu = { username: '', email: '', password: '' };
  editing: User | null = null;
  error = '';

  constructor(private http: HttpClient) {}

  ngOnInit() { this.load(); }

  edit(u: User) { this.editing = { ...u }; }

  load() {
    this.http.get<User[]>('/api/users').subscribe(u => this.users = u);
  }

  create() {
    this.error = '';
    this.http.post('/api/users', this.nu).subscribe({
      next: () => { this.nu = { username: '', email: '', password: '' }; this.load(); },
      error: e => this.error = Array.isArray(e?.error)
        ? e.error.map((x: any) => x.description).join(' ') : 'Create failed'
    });
  }

  save() {
    if (!this.editing) return;
    const { id, userName, email } = this.editing;
    this.http.put(`/api/users/${id}`, { username: userName, email }).subscribe({
      next: () => { this.editing = null; this.load(); },
      error: () => this.error = 'Update failed'
    });
  }

  remove(u: User) {
    if (!confirm(`Delete ${u.userName}?`)) return;
    this.http.delete(`/api/users/${u.id}`).subscribe(() => this.load());
  }
}
