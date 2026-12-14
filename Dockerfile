FROM python:3.12-slim
ARG RELEASE_VERSION=development
ARG DEMO_RELEASE=disabled
LABEL org.opencontainers.image.version=$RELEASE_VERSION
WORKDIR /app
COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt
COPY app.py revision_drain.py ./
COPY feature_demo.py release_access.py demo.html ./
COPY tests/oom_worker.py /app/oom_worker.py
ENV PYTHONUNBUFFERED=1
ENV DEMO_RELEASE=$DEMO_RELEASE
CMD ["python", "app.py"]
