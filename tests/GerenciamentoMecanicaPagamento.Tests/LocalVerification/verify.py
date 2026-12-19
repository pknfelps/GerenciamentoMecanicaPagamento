"""Consulta financeira local: DynamoDB real; OS/Atendimento simulados em loopback."""
import argparse
from contextlib import ExitStack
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
LOOPBACK = '127.0.0.1'
REPORT_NAME = 'verification.json'


def run(*args, env=None):
    result = subprocess.run(args, env=env, capture_output=True, text=True, encoding='utf-8',
                            creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
    if result.returncode:
        raise RuntimeError(f'{args[0]} retornou {result.returncode}: {result.stderr.strip()}')
    return result.stdout.strip()


def local_environment():
    prefixes = ('AWS_', 'DYNAMODB__', 'JWT__', 'RUNTIME__', 'MERCADOPAGO__', 'ORDERS__',
                'ATTENDANCE__', 'CATALOGSTOCK__', 'INTERNALTLS__', 'KESTREL__', 'INBOX__',
                'OUTBOX__', 'NOTIFICATIONS__', 'ASPNETCORE_', 'DOTNET_ENVIRONMENT', 'OTEL_', 'TELEMETRY__')
    clean = {k: v for k, v in os.environ.items() if not k.upper().startswith(prefixes)}
    clean.update(AWS_ACCESS_KEY_ID='local', AWS_SECRET_ACCESS_KEY='local', AWS_REGION='us-east-1',
                 AWS_EC2_METADATA_DISABLED='true', AWS_CLI_AUTO_PROMPT='off', AWS_MAX_ATTEMPTS='1',
                 NO_PROXY='127.0.0.1,localhost', no_proxy='127.0.0.1,localhost')
    return clean


class References(BaseHTTPRequestHandler):
    def log_message(self, *_):
        # The simulated service must not log request metadata or test credentials.
        return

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


def docker_endpoint(container):
    # DynamoDB Local has an HTTP listener. Require a literal loopback mapping and a valid port.
    address = run('docker', 'port', container, '8000/tcp')
    host, separator, port = address.rpartition(':')
    if host != LOOPBACK or separator != ':' or not port.isascii() or not port.isdecimal():
        raise RuntimeError('O DynamoDB deve estar publicado somente em loopback.')
    if not 1 <= int(port) <= 65535:
        raise RuntimeError('Porta inválida do DynamoDB Local.')
    return f'http://127.0.0.1:{int(port)}'


def dynamodb_client(endpoint, directory, env):
    def call(action, request):
        request_file = directory / 'request.json'
        request_file.write_text(json.dumps(request), encoding='utf-8')
        result = run('aws', '--endpoint-url', endpoint, '--region', 'us-east-1', '--no-cli-pager', '--output', 'json',
                     '--cli-connect-timeout', '2', '--cli-read-timeout', '5', 'dynamodb', action,
                     '--cli-input-json', 'file://' + request_file.as_posix(), env=env)
        return json.loads(result) if result else {}
    return call


def wait_for_database(aws):
    for attempt in range(30):
        try:
            tables = aws('list-tables', {})['TableNames']
        except RuntimeError:
            if attempt == 29:
                raise
            time.sleep(1)
            continue
        if tables:
            raise RuntimeError('O DynamoDB Local descartável deve iniciar vazio.')
        return


def seed_database(aws):
    names = {key: 'mecanica-local-pagamento-' + suffix for key, suffix in [
        ('QuotesTable', 'quotes'), ('IntegrationEventsTable', 'integration-events'), ('ChargesTable', 'charges'),
        ('OrderChargeStateTable', 'order-charge-state'), ('PaymentsTable', 'payments')]}
    S, N, H, R = 'S', 'N', 'HASH', 'RANGE'
    requests = [
        table(names['QuotesTable'], [('order_id', S), ('version', N), ('awaiting_partition', S), ('issued_at', S)],
              [('order_id', H), ('version', R)], [('QuoteDecisionWait', [('awaiting_partition', H), ('issued_at', R)], 'KEYS_ONLY')]),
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
            'status': {'S': 'AWAITING_DECISION'}, 'awaiting_partition': {'S': 'AWAITING_DECISION'},
            'total': {'N': '20'}, 'items': {'L': [{'M': {
                'type': {'S': 'SERVICE'}, 'resource_id': {'S': '44444444-4444-4444-8444-444444444444'},
                'description': {'S': 'Servico local de demonstracao'}, 'quantity': {'N': '1'},
                'unit_price': {'N': '20'}, 'subtotal': {'N': '20'}}}]}}
    aws('put-item', {'TableName': names['QuotesTable'], 'Item': item})
    return names


def verify_quote_wait_index(aws, names, checks):
    waiting = aws('query', {'TableName': names['QuotesTable'], 'IndexName': 'QuoteDecisionWait',
                            'KeyConditionExpression': 'awaiting_partition = :waiting',
                            'ExpressionAttributeValues': {':waiting': {'S': 'AWAITING_DECISION'}},
                            'ConsistentRead': False})['Items']
    if len(waiting) != 1 or set(waiting[0]) != {'order_id', 'version', 'awaiting_partition', 'issued_at'}:
        raise RuntimeError('Índice de espera não corresponde à fixture e projeção técnica locais.')
    checks['quote_wait_index'] = {'count': len(waiting), 'projection': 'KEYS_ONLY', 'version': 1}


def close_references(server):
    server.shutdown()
    server.server_close()


def start_references(directory, resources):
    openssl = shutil.which('openssl') or 'C:/Program Files/Git/usr/bin/openssl.exe'
    cert, key = directory / 'ca.pem', directory / 'server.key'
    run(openssl, 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1', '-subj', '/CN=127.0.0.1',
        '-addext', 'subjectAltName=IP:127.0.0.1', '-addext', 'basicConstraints=critical,CA:TRUE',
        '-addext', 'extendedKeyUsage=serverAuth', '-keyout', str(key), '-out', str(cert))
    tls = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    tls.load_cert_chain(cert, key)
    server = ThreadingHTTPServer((LOOPBACK, 0), References)
    try:
        server.socket = tls.wrap_socket(server.socket, server_side=True)
        threading.Thread(target=server.serve_forever, daemon=True).start()
    except Exception:
        server.server_close()
        raise
    resources.callback(close_references, server)
    return f'https://127.0.0.1:{server.server_port}', cert


def configure_host(env, names, endpoint, reference_url, cert, directory):
    service_token = directory / 'service-token'
    service_token.write_text(SERVICE_TOKEN, encoding='utf-8')
    customer_token = directory / 'customer.jwt'
    customer_token.write_text(token(), encoding='utf-8')
    env.update({f'DynamoDb__{key}': value for key, value in names.items()})
    env.update(AWS_ENDPOINT_URL_DYNAMODB=endpoint, DynamoDb__Region='us-east-1', DynamoDb__ChargesByOrderIndex='ChargesByOrder',
               Jwt__Issuer='payment-local', Jwt__Audience='payment-local', Jwt__Key=KEY,
               Inbox__Enabled='false', Outbox__Enabled='false', Notifications__Enabled='false', Telemetry__Enabled='false',
               InternalTls__CaFile=str(cert), Orders__BaseUrl=reference_url, Attendance__BaseUrl=reference_url,
               Orders__ServiceAccountTokenFile=str(service_token), Attendance__ServiceAccountTokenFile=str(service_token))
    return customer_token


def stop_host(host):
    if host.poll() is None:
        host.terminate()
    try:
        host.wait(timeout=10)
    except subprocess.TimeoutExpired:
        host.kill()
        host.wait(timeout=10)


def start_host(repo, dll, output, env, resources):
    with socket.socket() as port_socket:
        port_socket.bind((LOOPBACK, 0))
        port = port_socket.getsockname()[1]
    base_url = f'http://127.0.0.1:{port}'
    log = resources.enter_context((output / 'host.log').open('w', encoding='utf-8'))
    host = subprocess.Popen(['dotnet', str(dll), '--urls', base_url], cwd=repo, env=env, stdout=log,
                            stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL,
                            creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
    resources.callback(stop_host, host)
    return host, base_url


def http_client(base_url):
    opener = build_opener(ProxyHandler({}))

    def get(path, bearer=None):
        request = Request(base_url + path, headers={'Authorization': 'Bearer ' + bearer} if bearer else {})
        try:
            with opener.open(request, timeout=5) as response:
                return response.status, response.read().decode()
        except HTTPError as error:
            return error.code, error.read().decode()
    return get


def wait_for_host(host, get):
    for _ in range(60):
        if host.poll() is not None:
            raise RuntimeError('Host encerrou; consulte artifacts/local-payment/host.log.')
        try:
            if get('/health/startup') == (200, 'Healthy'):
                return
        except (URLError, TimeoutError):
            # The local host may still be initializing its HTTP listener.
            pass
        time.sleep(.5)
    raise RuntimeError('Host não ficou disponível em loopback.')


def verify_probes(get, checks):
    for probe in ['startup', 'live', 'ready']:
        status, body = get('/health/' + probe)
        checks[probe] = {'status': status, 'body': body}
        if (status, body) != (200, 'Healthy'):
            raise RuntimeError(f'Probe {probe} não aprovada: {status}.')


def verify_financial_query(get, customer_token, checks):
    path = f'/Orders/{ORDER}/payment-details'
    unauthenticated = get(path)[0]
    authenticated, body = get(path, customer_token.read_text())
    if unauthenticated != 401 or authenticated != 200:
        raise RuntimeError('Consulta financeira não apresentou os status esperados.')
    quote = json.loads(body)['quote']
    if (quote['version'], quote['total'], quote['currency']) != (1, 20, 'BRL'):
        raise RuntimeError('Consulta financeira não correspondeu à fixture local.')
    checks['financial_query'] = {'unauthenticated': unauthenticated, 'authenticated': authenticated,
                                 'quote_version': quote['version'], 'total': quote['total'], 'currency': quote['currency']}


def run_verification(repo, dll, output, report, serve, resources):
    directory = Path(resources.enter_context(tempfile.TemporaryDirectory(prefix='req-11-05-payment-'))).resolve()
    assert directory.parent == Path(tempfile.gettempdir()).resolve() and directory.name.startswith('req-11-05-payment-')
    env = local_environment()
    container = run('docker', 'run', '--detach', '--rm', '--name', f'mecanica-pagamento-req11-05-{uuid4().hex[:12]}',
                    '--publish', '127.0.0.1::8000', IMAGE, '-jar', 'DynamoDBLocal.jar', '-inMemory', '-sharedDb')
    resources.callback(run, 'docker', 'rm', '--force', container)
    endpoint = docker_endpoint(container)
    report['dynamodb_image'] = run('docker', 'image', 'inspect', IMAGE, '--format', '{{.Id}}')
    aws = dynamodb_client(endpoint, directory, env)
    wait_for_database(aws)
    names = seed_database(aws)
    verify_quote_wait_index(aws, names, report['checks'])
    reference_url, cert = start_references(directory, resources)
    customer_token = configure_host(env, names, endpoint, reference_url, cert, directory)
    host, base_url = start_host(repo, dll, output, env, resources)
    get = http_client(base_url)
    wait_for_host(host, get)
    verify_probes(get, report['checks'])
    verify_financial_query(get, customer_token, report['checks'])
    report.update(result='passed', base_url=base_url, customer_token_file=str(customer_token))
    write_report(output, report)
    print(json.dumps({'result': 'passed', 'health': 200, 'financial_query': 200, 'total': 20, 'currency': 'BRL',
                      'base_url': base_url, 'report': str(output / REPORT_NAME)}), flush=True)
    if serve:
        print('Ensaio ativo; Ctrl+C encerra host, referencias e DynamoDB.', flush=True)
        while host.poll() is None:
            time.sleep(1)


def write_report(output, report):
    (output / REPORT_NAME).write_text(json.dumps(report, indent=2), encoding='utf-8')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--serve', action='store_true', help='Mantém o ensaio até Ctrl+C.')
    parser.add_argument('--repo', type=Path, default=Path(__file__).resolve().parents[3])
    args = parser.parse_args()
    repo = args.repo.resolve()
    dll = repo / 'src/GerenciamentoMecanicaPagamento/bin/Release/net10.0/GerenciamentoMecanicaPagamento.dll'
    if not dll.is_file():
        raise RuntimeError('Execute dotnet build GerenciamentoMecanicaPagamento.slnx -c Release antes do ensaio.')
    output = repo / 'artifacts/local-payment'
    output.mkdir(parents=True, exist_ok=True)
    report = {'source_commit': run('git', '-C', str(repo), 'rev-parse', 'HEAD'),
              'fixture': {'order_id': ORDER, 'customer_id': CUSTOMER, 'quote_version': 1, 'total': 20, 'currency': 'BRL'},
              'checks': {}, 'result': 'failed', 'cleanup': {}}
    try:
        with ExitStack() as resources:
            try:
                run_verification(repo, dll, output, report, args.serve, resources)
            except KeyboardInterrupt:
                if report['result'] != 'passed':
                    raise
        report['cleanup'] = {'host_stopped': True, 'references_stopped': True, 'container_removed': True, 'temporary_files_removed': True}
    finally:
        write_report(output, report)


if __name__ == '__main__':
    main()
