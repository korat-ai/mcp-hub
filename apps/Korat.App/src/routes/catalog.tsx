import { createFileRoute } from '@tanstack/react-router';
import { CatalogPage } from '@/catalog/CatalogPage';

export const Route = createFileRoute('/catalog')({
  component: CatalogPage,
});
