import { Routes } from '@angular/router';
import { authGuard } from './auth.interceptor';
import { LoginComponent } from './login.component';
import { UsersComponent } from './users.component';
import { SettingsComponent } from './settings.component';
import { ChatComponent } from './chat.component';
import { LogsComponent } from './logs.component';
import { AuditComponent } from './audit.component';

export const routes: Routes = [
  { path: 'login', component: LoginComponent },
  { path: 'users', component: UsersComponent, canActivate: [authGuard] },
  { path: 'settings', component: SettingsComponent, canActivate: [authGuard] },
  { path: 'chat', component: ChatComponent, canActivate: [authGuard] },
  { path: 'logs', component: LogsComponent, canActivate: [authGuard] },
  { path: 'audit', component: AuditComponent, canActivate: [authGuard] },
  { path: '', pathMatch: 'full', redirectTo: 'users' },
  { path: '**', redirectTo: 'users' }
];
