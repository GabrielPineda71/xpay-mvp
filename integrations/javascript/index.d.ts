export interface CreatePayment {
  monto: number;
  moneda?: 'COP';
  referenciaPedido: string;
  descripcion?: string;
  compradorNombre?: string;
  compradorEmail?: string;
  retornoUrl?: string;
}
export interface Payment {
  idPublico: string;
  referenciaPedido: string;
  monto: number;
  moneda: 'COP';
  estado: 'CREATING' | 'PENDING' | 'PAID' | 'EXPIRED' | 'CANCELLED' | 'REVIEW' | 'GENERATION_UNCERTAIN';
  checkoutUrl: string;
  qrData?: string | null;
  venceUtc: string;
  pago?: { idPublico: string; estado: 'PAID' | 'REVIEW'; monto: number; moneda: string; fecha: string } | null;
}
export interface PaymentSnapshot {
  idIntegracion: string;
  idComercio: number;
  tiendaOrigen: string;
  cobro: Payment;
}
export interface PaidEvent {
  type: 'payment.paid';
  eventId: string;
  createdAt: string;
  data: { idCobro: string; idIntegracion: string; idComercio: number; tiendaOrigen: string;
    referenciaPedido: string; monto: number; moneda: 'COP'; estado: 'PAID'; idPago: string };
}
export interface ChallengeEvent {
  type: 'integration.challenge'; eventId: string; createdAt: string; challenge: string;
}
export class XpayApiError extends Error { status: number; code: string | null }
export class XpayCreationUncertainError extends Error { idempotencyKey: string }
export class XpayClient {
  constructor(options: { apiKey: string; apiOrigin?: string; timeoutMs?: number; fetch?: typeof fetch });
  createPayment(input: CreatePayment, idempotencyKey: string): Promise<PaymentSnapshot>;
  recoverIntent(idempotencyKey: string): Promise<PaymentSnapshot | null>;
  getPayment(idPublico: string): Promise<PaymentSnapshot | null>;
}
export function newIdempotencyKey(): string;
export function amountInCents(value: number): number;
export function validateCheckoutUrl(value: string, apiOrigin: string): string;
export function verifyWebhook(options: { rawBody: Uint8Array; headers: Headers | Record<string, string | string[]>;
  secret: string; now?: number; toleranceSeconds?: number }): PaidEvent | ChallengeEvent;
export function challengeReply(event: ChallengeEvent, secret: string): { challenge: string; signature: string };
export function assertConfirmedPayment(event: PaidEvent, snapshot: PaymentSnapshot,
  expectedOrder: { idIntegracion: string; idComercio: number; tiendaOrigen: string;
    idCobro: string; referenciaPedido: string; monto: number }): { idCobro: string; idPago: string; monto: number; moneda: 'COP' };
