export type UserRole = 'admin' | 'member' | 'viewer';

export interface UserProfile {
  id: number;
  displayName: string;
  role: UserRole;
  lastLoginLabel: string | null;
  badges: string[];
}