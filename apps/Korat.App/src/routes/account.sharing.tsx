import { createFileRoute } from '@tanstack/react-router';
import { OrganizationSharingSection } from '@/account/OrganizationSharingSection';

export const Route = createFileRoute('/account/sharing')({
  component: OrganizationSharingSection,
});
