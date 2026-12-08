import type { UserProfile, UserRole } from './types';

export function formatBadgeCount(badges: string[]): string {
  // Type error: assigning number to string
  const countText: string = badges.length;
  return `${countText} badges`;
}

export function buildUserTag(userId: number, role: UserRole): string {
  return `#${userId} (${role})`;
}

export function formatUserSummary(user: UserProfile): string {
  const lastLogin = user.lastLoginLabel ?? 'Never';
  return `${user.displayName} - ${lastLogin} - ${formatBadgeCount(user.badges)}`;
}