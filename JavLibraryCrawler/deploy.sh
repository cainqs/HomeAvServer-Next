#!/bin/bash

# 停止并删除旧的同名容器
echo "清理旧容器..."
docker-compose down

# 构建并启动新容器
echo "构建并启动新容器..."
docker-compose build --no-cache
docker-compose up -d

echo "部署完成！"