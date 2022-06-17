FROM python:3.13.18-alpine

RUN pip install --no-cache-dir websockify==0.13.0 \
    && adduser -D -u 10001 bridge

COPY remember_proxy.py /app/remember_proxy.py
ENV CHESS_SERVER_HOST=chess-server
USER 10001
EXPOSE 6080

ENTRYPOINT ["python", "/app/remember_proxy.py"]
