import { defineMessages } from './index';

export const catalogReturnMessages = defineMessages({
  en: {
    reminder: 'You opened the access guide. Return to the service to check for a request.',
    returnToService: 'Return to service',
    dismiss: 'Dismiss return reminder',
    unavailable: 'We could not verify the previous service. Choose a service from the catalog.',
  },
  ru: {
    reminder: 'Вы открывали инструкцию. Вернитесь к сервису, чтобы проверить статус заявки.',
    returnToService: 'Вернуться к сервису',
    dismiss: 'Скрыть напоминание о возврате',
    unavailable: 'Не удалось проверить прежний сервис. Выберите сервис из каталога.',
  },
  es: {
    reminder: 'Abriste la guía de acceso. Vuelve al servicio para consultar el estado de la solicitud.',
    returnToService: 'Volver al servicio',
    dismiss: 'Ocultar recordatorio de regreso',
    unavailable: 'No pudimos verificar el servicio anterior. Elige uno del catálogo.'
  },
});
