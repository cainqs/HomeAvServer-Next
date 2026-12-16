#!/bin/bash

# JavLibrary Docker Startup Script

echo "=== JavLibrary Docker Setup ==="

# Check if Docker is installed
if ! command -v docker &> /dev/null; then
    echo "Docker is not installed. Please install Docker first."
    exit 1
fi

# Check if docker-compose is available
if command -v docker-compose &> /dev/null; then
    COMPOSE_CMD="docker-compose"
elif docker compose version &> /dev/null; then
    COMPOSE_CMD="docker compose"
else
    echo "Docker Compose is not installed. Please install Docker Compose first."
    exit 1
fi

# Build and start containers
echo "Building and starting containers..."
$COMPOSE_CMD up -d --build

echo ""
echo "=== Services Started ==="
echo "API:  http://localhost:9091"
echo "Web:  http://localhost:9092"
echo ""
echo "Login credentials:"
echo "  Username: ${JAVLIBRARY_USERNAME:-<username>}"
echo "  Password: ${JAVLIBRARY_PASSWORD:-<password>}"
echo ""
echo "To view logs: $COMPOSE_CMD logs -f"
echo "To stop: $COMPOSE_CMD down"