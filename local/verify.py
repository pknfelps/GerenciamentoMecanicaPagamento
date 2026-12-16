"""Consulta financeira local: DynamoDB real; OS/Atendimento simulados em loopback."""
import argparse
import base64
from datetime import datetime, timezone
import hashlib
import hmac
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import shutil
import socket
import ssl
import subprocess
import tempfile
import threading
import time
from urllib.error import HTTPError, URLError
from urllib.parse import urlsplit
from urllib.request import build_opener, ProxyHandler, Request
from uuid import uuid4

ORDER = '22222222-2222-4222-8222-222222222222'
CUSTOMER = '11111111-1111-4111-8111-111111111111'
KEY = 'payment-local-only-signing-key-at-least-32-characters'
SERVICE_TOKEN = 'payment-local-synthetic-service-token'
IMAGE = 'amazon/dynamodb-local:3.3.2'


def run(*args, env=None):
    result = subprocess.run(args, env=env, capture_output=True, text=True, encoding='utf-8',
                            creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
    if result.returncode:
        raise RuntimeError(f'{args[0]} retornou {result.returncode}: {result.stderr.strip()}')
    return result.stdout.strip()


def local_environment():
    prefixes = ('AWS_', 'DYNAMODB__', 'JWT__', 'RUNTIME__', 'MERCADOPAGO__', 'ORDERS__',
                'ATTENDANCE__', 'CATALOGSTOCK__', 'INTERNALTLS__', 'KESTREL__', 'INBOX__',
                'OUTBOX__', 'NOTIFICATIONS__', 'ASPNETCORE_', 'DOTNET_ENVIRONMENT')
    clean = {k: v for k, v in os.environ.items() if not k.upper().startswith(prefixes)}
    clean.update(AWS_ACCESS_KEY_ID='local', AWS_SECRET_ACCESS_KEY='local', AWS_REGION='us-east-1',
                 AWS_EC2_METADATA_DISABLED='true', AWS_CLI_AUTO_PROMPT='off', AWS_MAX_ATTEMPTS='1',
                 NO_PROXY='127.0.0.1,localhost', no_proxy='127.0.0.1,localhost')
    return clean


class References(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def do_GET(self):
        path = urlsplit(self.path)
        status, body = 200, None
        if self.headers.get('Authorization') != 'Bearer ' + SERVICE_TOKEN:
            status, body = 401, {}
        elif path.path == f'/internal/orders/{ORDER}/ownership':
            body = {'order_id': ORDER, 'customer_id': CUSTOMER}
        elif path.path == '/Customers' and path.query == f'id={CUSTOMER}':
            body = [{'id': CUSTOMER, 'status': 'Active'}]
        else:
            status, body = 404, {}
        payload = json.dumps(body).encode()
        self.send_response(status)
        self.send_header('Content-Type', 'application/json')
        self.send_header('Content-Length', str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)


def token():
    def encode(value):
        return base64.urlsafe_b64encode(json.dumps(value, separators=(',', ':')).encode()).decode().rstrip('=')
    header = encode({'alg': 'HS256', 'typ': 'JWT'})
    payload = encode({'sub': CUSTOMER, 'role': 'Customer', 'iss': 'payment-local', 'aud': 'payment-local',
                      'exp': int(time.time()) + 3600})
    unsigned = f'{header}.{payload}'
    signature = base64.urlsafe_b64encode(hmac.new(KEY.encode(), unsigned.encode(), hashlib.sha256).digest()).decode().rstrip('=')
    return f'{unsigned}.{signature}'


def table(name, attributes, keys, indexes=()):
    request = {'TableName': name, 'BillingMode': 'PAY_PER_REQUEST',
               'AttributeDefinitions': [{'AttributeName': k, 'AttributeType': t} for k, t in attributes],
               'KeySchema': [{'AttributeName': k, 'KeyType': t} for k, t in keys]}
    if indexes:
        request['GlobalSecondaryIndexes'] = [
            {'IndexName': name, 'KeySchema': [{'AttributeName': k, 'KeyType': t} for k, t in keys],
             'Projection': {'ProjectionType': projection}} for name, keys, projection in indexes]
    return request


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--serve', action='store_true', help='Mantém o ensaio até Ctrl+C.')
    parser.add_argument('--repo', type=Path, default=Path(__file__).resolve().parent.parent)
    args = parser.parse_args()
    repo = args.repo.resolve()
    dll = repo / 'src/GerenciamentoMecanicaPagamento/bin/Release/net10.0/GerenciamentoMecanicaPagamento.dll'
    if not dll.is_file():
        raise RuntimeError('Execute dotnet build GerenciamentoMecanicaPagamento.slnx -c Release antes do ensaio.')
    output = repo / 'artifacts/local-payment'
    output.mkdir(parents=True, exist_ok=True)
    openssl = shutil.which('openssl') or 'C:/Program Files/Git/usr/bin/openssl.exe'
    report = {'source_commit': run('git', '-C', str(repo), 'rev-parse', 'HEAD'),
              'fixture': {'order_id': ORDER, 'customer_id': CUSTOMER, 'quote_version': 1, 'total': 20, 'currency': 'BRL'},
              'checks': {}, 'result': 'failed', 'cleanup': {}}
    temp = tempfile.TemporaryDirectory(prefix='req-11-05-payment-')
    directory = Path(temp.name).resolve()
    assert directory.parent == Path(tempfile.gettempdir()).resolve() and directory.name.startswith('req-11-05-payment-')
    container = None
    host = None
    server = None
    log = None
    try:
        env = local_environment()
        container = run('docker', 'run', '--detach', '--rm', '--name', f'mecanica-pagamento-req11-05-{uuid4().hex[:12]}',
                        '--publish', '127.0.0.1::8000', IMAGE, '-jar', 'DynamoDBLocal.jar', '-inMemory', '-sharedDb')
        endpoint = 'http://' + run('docker', 'port', container, '8000/tcp')
        if urlsplit(endpoint).hostname != '127.0.0.1':
            raise RuntimeError('O DynamoDB deve estar publicado somente em loopback.')
        report['dynamodb_image'] = run('docker', 'image', 'inspect', IMAGE, '--format', '{{.Id}}')
        def aws(action, request):
            request_file = directory / 'request.json'
            request_file.write_text(json.dumps(request), encoding='utf-8')
            result = run('aws', '--endpoint-url', endpoint, '--region', 'us-east-1', '--no-cli-pager', '--output', 'json',
                                  '--cli-connect-timeout', '2', '--cli-read-timeout', '5', 'dynamodb', action,
                         '--cli-input-json', 'file://' + request_file.as_posix(), env=env)
            return json.loads(result) if result else {}
        for attempt in range(30):
            try:
                assert aws('list-tables', {})['TableNames'] == []
                break
            except RuntimeError:
                if attempt == 29:
                    raise
                time.sleep(1)
        names = {key: 'mecanica-local-pagamento-' + suffix for key, suffix in [
            ('QuotesTable', 'quotes'), ('IntegrationEventsTable', 'integration-events'), ('ChargesTable', 'charges'),
            ('OrderChargeStateTable', 'order-charge-state'), ('PaymentsTable', 'payments')]}
        S, N, H, R = 'S', 'N', 'HASH', 'RANGE'
        requests = [
            table(names['QuotesTable'], [('order_id', S), ('version', N)], [('order_id', H), ('version', R)]),
            table(names['IntegrationEventsTable'], [(k, S) for k in ['event_key', 'outbox_partition', 'outbox_position', 'notification_partition', 'notification_due_at']],
                  [('event_key', H)], [('OutboxWork', [('outbox_partition', H), ('outbox_position', R)], 'KEYS_ONLY'),
                                       ('NotificationWork', [('notification_partition', H), ('notification_due_at', R)], 'KEYS_ONLY')]),
            table(names['ChargesTable'], [(k, S) for k in ['charge_id', 'order_id', 'created_at']], [('charge_id', H)],
                  [('ChargesByOrder', [('order_id', H), ('created_at', R)], 'ALL')]),
            table(names['OrderChargeStateTable'], [('order_id', S)], [('order_id', H)]),
            table(names['PaymentsTable'], [('charge_id', S), ('provider_payment_id', S)], [('charge_id', H), ('provider_payment_id', R)])]
        for request in requests:
            aws('create-table', request)
        item = {'order_id': {'S': ORDER}, 'version': {'N': '1'},
                'lock_operation_id': {'S': '33333333-3333-4333-8333-333333333333'},
                'issued_at': {'S': datetime.now(timezone.utc).isoformat()}, 'currency': {'S': 'BRL'},
                'status': {'S': 'AWAITING_DECISION'}, 'total': {'N': '20'}, 'items': {'L': [{'M': {
                    'type': {'S': 'SERVICE'}, 'resource_id': {'S': '44444444-4444-4444-8444-444444444444'},
                    'description': {'S': 'Servico local de demonstracao'}, 'quantity': {'N': '1'},
                    'unit_price': {'N': '20'}, 'subtotal': {'N': '20'}}}]}}
        aws('put-item', {'TableName': names['QuotesTable'], 'Item': item})
        cert, key = directory / 'ca.pem', directory / 'server.key'
        run(openssl, 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1', '-subj', '/CN=127.0.0.1',
            '-addext', 'subjectAltName=IP:127.0.0.1', '-addext', 'basicConstraints=critical,CA:TRUE',
            '-addext', 'extendedKeyUsage=serverAuth', '-keyout', str(key), '-out', str(cert))
        server = ThreadingHTTPServer(('127.0.0.1', 0), References)
        tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        tls.load_cert_chain(cert, key)
        server.socket = tls.wrap_socket(server.socket, server_side=True)
        threading.Thread(target=server.serve_forever, daemon=True).start()
        reference_url = f'https://127.0.0.1:{server.server_port}'
        service_token = directory / 'service-token'
        service_token.write_text(SERVICE_TOKEN, encoding='utf-8')
        customer_token = directory / 'customer.jwt'
        customer_token.write_text(token(), encoding='utf-8')
        with socket.socket() as port_socket:
            port_socket.bind(('127.0.0.1', 0))
            port = port_socket.getsockname()[1]
        base_url = f'http://127.0.0.1:{port}'
        env.update({f'DynamoDb__{key}': value for key, value in names.items()})
        env.update(AWS_ENDPOINT_URL_DYNAMODB=endpoint, DynamoDb__Region='us-east-1', DynamoDb__ChargesByOrderIndex='ChargesByOrder',
                   Jwt__Issuer='payment-local', Jwt__Audience='payment-local', Jwt__Key=KEY,
                   Inbox__Enabled='false', Outbox__Enabled='false', Notifications__Enabled='false',
                   InternalTls__CaFile=str(cert), Orders__BaseUrl=reference_url, Attendance__BaseUrl=reference_url,
                   Orders__ServiceAccountTokenFile=str(service_token), Attendance__ServiceAccountTokenFile=str(service_token))
        log = (output / 'host.log').open('w', encoding='utf-8')
        host = subprocess.Popen(['dotnet', str(dll), '--urls', base_url], cwd=repo, env=env, stdout=log, stderr=subprocess.STDOUT,
                                stdin=subprocess.DEVNULL, creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
        opener = build_opener(ProxyHandler({}))
        def get(path, bearer=None):
            request = Request(base_url + path, headers={'Authorization': 'Bearer ' + bearer} if bearer else {})
            try:
                with opener.open(request, timeout=5) as response:
                    return response.status, response.read().decode()
            except HTTPError as error:
                return error.code, error.read().decode()
        for attempt in range(60):
            if host.poll() is not None:
                raise RuntimeError('Host encerrou; consulte artifacts/local-payment/host.log.')
            try:
                if get('/health/startup') == (200, 'Healthy'):
                    break
            except (URLError, TimeoutError):
                pass
            if attempt == 59:
                raise RuntimeError('Host não ficou disponível em loopback.')
            time.sleep(.5)
        for probe in ['startup', 'live', 'ready']:
            result = get('/health/' + probe)
            report['checks'][probe] = {'status': result[0], 'body': result[1]}
            if result != (200, 'Healthy'):
                raise RuntimeError(f'Probe {probe} não aprovada: {result[0]}.')
        path = f'/Orders/{ORDER}/payment-details'
        unauthenticated = get(path)[0]
        authenticated, body = get(path, customer_token.read_text())
        snapshot = json.loads(body)
        if unauthenticated != 401 or authenticated != 200 or snapshot['quote']['total'] != 20 or snapshot['quote']['currency'] != 'BRL':
            raise RuntimeError('Consulta financeira não correspondeu à fixture local.')
        report['checks']['financial_query'] = {'unauthenticated': unauthenticated, 'authenticated': authenticated,
                                                'quote_version': snapshot['quote']['version'], 'total': snapshot['quote']['total'],
                                                'currency': snapshot['quote']['currency']}
        report.update(result='passed', base_url=base_url, customer_token_file=str(customer_token))
        (output / 'verification.json').write_text(json.dumps(report, indent=2), encoding='utf-8')
        print(json.dumps({'result': 'passed', 'health': 200, 'financial_query': 200, 'total': 20, 'currency': 'BRL',
                          'base_url': base_url, 'report': str(output / 'verification.json')}), flush=True)
        if args.serve:
            print('Ensaio ativo; Ctrl+C encerra host, referencias e DynamoDB.', flush=True)
            while host.poll() is None:
                time.sleep(1)
    except KeyboardInterrupt:
        pass
    finally:
        if host is not None:
            if host.poll() is None:
                host.terminate()
            try:
                host.wait(timeout=10)
            except subprocess.TimeoutExpired:
                host.kill()
                host.wait(timeout=10)
        if log is not None:
            log.close()
        if server is not None:
            server.shutdown()
            server.server_close()
        if container is not None:
            run('docker', 'rm', '--force', container)
        temp.cleanup()
        report['cleanup'] = {'host_stopped': True, 'references_stopped': True, 'container_removed': True, 'temporary_files_removed': True}
        (output / 'verification.json').write_text(json.dumps(report, indent=2), encoding='utf-8')


if __name__ == '__main__':
    main()
