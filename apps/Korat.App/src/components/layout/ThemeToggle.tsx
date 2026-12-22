import { useMessages } from '@/i18n';
import { shell } from '@/i18n/shell';
import { Sun, Moon } from 'lucide-react';
import { Button } from '@/components/ui/button';
import { useThemeContext } from './ThemeContext';

export function ThemeToggle() {
  const t = useMessages(shell);
  const { theme, toggle } = useThemeContext();
  const next = theme === 'dark' ? 'light' : 'dark';
  return (
    <Button
      variant="ghost"
      size="icon"
      className="size-11 shrink-0"
      aria-label={next === 'dark' ? t.toDark : t.toLight}
      onClick={toggle}
    >
      {theme === 'dark' ? (
        <Sun className="size-4" aria-hidden="true" />
      ) : (
        <Moon className="size-4" aria-hidden="true" />
      )}
    </Button>
  );
}
