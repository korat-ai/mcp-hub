import { createFileRoute } from '@tanstack/react-router';
import { SharedServicesSection } from '@/account/SharedServicesSection';

export const Route = createFileRoute('/account/services')({
  component: SharedServicesSection,
});
