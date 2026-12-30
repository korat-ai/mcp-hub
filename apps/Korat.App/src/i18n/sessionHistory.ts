import type { SessionCloseReason } from '@/types/api';
import { defineMessages } from './index';

// A session can also reactivate after idle time. Its close reason alone does not prove a service restart.
export const sessionCloseReasons = defineMessages<SessionCloseReason>({
  en: {
    Completed: 'Session completed',
    Revoked: 'Access revoked',
    ServerDisabled: 'Server disabled',
    ServerUnavailable: 'Server unavailable',
    PublisherOffline: 'Publisher node offline',
    PayloadLimitExceeded: 'Data size limit exceeded',
    CryptoFailure: 'Encryption error',
    UserClosed: 'Closed by the user',
    ServiceRestart: 'Session did not resume',
    Error: 'Connection error',
    Abandoned: 'Session closed automatically',
  },
  ru: {
    Completed: 'Сеанс завершён',
    Revoked: 'Доступ отозван',
    ServerDisabled: 'Сервер отключён',
    ServerUnavailable: 'Сервер недоступен',
    PublisherOffline: 'Узел издателя не в сети',
    PayloadLimitExceeded: 'Превышен лимит размера данных',
    CryptoFailure: 'Ошибка шифрования',
    UserClosed: 'Закрыт пользователем',
    ServiceRestart: 'Сеанс не возобновился',
    Error: 'Ошибка соединения',
    Abandoned: 'Сеанс закрыт автоматически',
  },
  es: {
    Completed: 'Sesión finalizada',
    Revoked: 'Acceso revocado',
    ServerDisabled: 'Servidor desactivado',
    ServerUnavailable: 'Servidor no disponible',
    PublisherOffline: 'Nodo publicador sin conexión',
    PayloadLimitExceeded: 'Límite de tamaño de datos excedido',
    CryptoFailure: 'Error de cifrado',
    UserClosed: 'Cierre por el usuario',
    ServiceRestart: 'No se reanudó la sesión',
    Error: 'Error de conexión',
    Abandoned: 'Cierre automático de la sesión',
  },
});

export const sessionHistoryMessages = defineMessages({
  en: {
    encrypted: 'End-to-end encrypted',
    notEncrypted: 'No end-to-end encryption',
    unknownReason: 'Reason unavailable',
    activeHint: 'The connection is reported as active.',
    deniedHint: 'This connection was denied.',
    reconnectHint: 'If access is still valid, reconnect in the app with the same account and select the previous Space.',
  },
  ru: {
    encrypted: 'Сквозное шифрование',
    notEncrypted: 'Без сквозного шифрования',
    unknownReason: 'Причина недоступна',
    activeHint: 'Соединение отмечено как активное.',
    deniedHint: 'В этом подключении было отказано.',
    reconnectHint: 'Если доступ сохранился, подключитесь в приложении с тем же аккаунтом и выберите прежнее Пространство.',
  },
  es: {
    encrypted: 'Cifrado de extremo a extremo',
    notEncrypted: 'Sin cifrado de extremo a extremo',
    unknownReason: 'Motivo no disponible',
    activeHint: 'La conexión figura como activa.',
    deniedHint: 'Esta conexión fue denegada.',
    reconnectHint: 'Si conservas el acceso, vuelve a conectarte en la aplicación con la misma cuenta y selecciona el mismo espacio.',
  },
});
