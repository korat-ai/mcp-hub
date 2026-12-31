import { useMessages } from '@/i18n';
import { publicationMessages } from '@/i18n/publication';

export function SpaceBindingLabel({ bindingId, id }: { bindingId: string; id?: string }) {
  const t = useMessages(publicationMessages);
  return (
    <p id={id} className="wrap-anywhere text-xs text-muted-foreground">
      {t.bindingId}: <bdi dir="ltr"><code>{bindingId}</code></bdi>
    </p>
  );
}
